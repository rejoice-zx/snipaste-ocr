param([Parameter(Mandatory)][string] $LanguageTag)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$ocrType = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
$resultType = [Windows.Media.Ocr.OcrResult, Windows.Foundation, ContentType=WindowsRuntime]
$decoderType = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Foundation, ContentType=WindowsRuntime]
$bitmapType = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Foundation, ContentType=WindowsRuntime]
$pixelFormat = [Windows.Graphics.Imaging.BitmapPixelFormat, Windows.Foundation, ContentType=WindowsRuntime]::Bgra8
$alphaMode = [Windows.Graphics.Imaging.BitmapAlphaMode, Windows.Foundation, ContentType=WindowsRuntime]::Premultiplied
$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -like 'IAsyncOperation*'
} | Select-Object -First 1

function Get-WinRtResult($operation, [type] $resultType) {
    $task = $asTask.MakeGenericMethod($resultType).Invoke($null, @($operation))
    $task.GetAwaiter().GetResult()
}

function Read-Lines($bitmap, $language) {
    $engine = $ocrType::TryCreateFromLanguage($language)
    $result = Get-WinRtResult ($engine.RecognizeAsync($bitmap)) $resultType
    foreach ($line in $result.Lines) {
        $boxes = @($line.Words | ForEach-Object BoundingRect)
        $x = $boxes | ForEach-Object { $_.X; $_.X + $_.Width } | Measure-Object -Minimum -Maximum
        $y = $boxes | ForEach-Object { $_.Y; $_.Y + $_.Height } | Measure-Object -Minimum -Maximum
        [pscustomobject]@{ Text = $line.Text; Left = $x.Minimum; Right = $x.Maximum
            CenterY = ($y.Minimum + $y.Maximum) / 2; Height = $y.Maximum - $y.Minimum }
    }
}

function Test-Overlap($first, $second) {
    [Math]::Abs($first.CenterY - $second.CenterY) -lt [Math]::Max($first.Height, $second.Height) / 2 -and
    $first.Left -lt $second.Right -and $second.Left -lt $first.Right
}

# Adds the lines only one engine found, keeping the top-to-bottom order.
function Add-MissingLines($lines, $extras) {
    $merged = [System.Collections.ArrayList]@($lines)
    foreach ($extra in $extras) {
        if ($merged | Where-Object { Test-Overlap $_ $extra }) { continue }
        $index = 0
        while ($index -lt $merged.Count -and $merged[$index].CenterY -le $extra.CenterY) { $index++ }
        $merged.Insert($index, $extra)
    }
    $merged
}

$png = [System.IO.MemoryStream]::new()
$bitmap = $null
try {
    # Read the image first so the parent process never writes to a closed pipe.
    [Console]::OpenStandardInput().CopyTo($png)
    $bytes = $png.ToArray()
    if ($bytes.Length -gt 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        # .NET puts a BOM in front of the image when the system code page is UTF-8.
        $png.Dispose()
        $png = [System.IO.MemoryStream]::new($bytes, 3, $bytes.Length - 3)
    }
    $languages = $ocrType::AvailableRecognizerLanguages | Where-Object {
        $_.LanguageTag -eq $LanguageTag -or ($LanguageTag -eq 'auto' -and $_.LanguageTag -in 'en-US', 'zh-Hans-CN')
    }
    if (-not $languages) { exit 2 }
    $png.Position = 0
    $stream = [System.IO.WindowsRuntimeStreamExtensions]::AsRandomAccessStream($png)
    $decoder = Get-WinRtResult ($decoderType::CreateAsync($stream)) $decoderType
    $longestSide = [Math]::Max($decoder.PixelWidth, $decoder.PixelHeight)
    $desiredScale = if ($longestSide -lt 900) { 2.0 } else { 1.0 }
    $scale = [Math]::Min($desiredScale, [double]$ocrType::MaxImageDimension / $longestSide)
    if ($scale -ne 1) {
        $transform = [Windows.Graphics.Imaging.BitmapTransform, Windows.Foundation, ContentType=WindowsRuntime]::new()
        $transform.ScaledWidth = [uint32][Math]::Max(1, [Math]::Floor($decoder.PixelWidth * $scale))
        $transform.ScaledHeight = [uint32][Math]::Max(1, [Math]::Floor($decoder.PixelHeight * $scale))
        $transform.InterpolationMode = [Windows.Graphics.Imaging.BitmapInterpolationMode, Windows.Foundation, ContentType=WindowsRuntime]::Cubic
        $orientation = [Windows.Graphics.Imaging.ExifOrientationMode, Windows.Foundation, ContentType=WindowsRuntime]::IgnoreExifOrientation
        $color = [Windows.Graphics.Imaging.ColorManagementMode, Windows.Foundation, ContentType=WindowsRuntime]::DoNotColorManage
        $bitmap = Get-WinRtResult ($decoder.GetSoftwareBitmapAsync($pixelFormat, $alphaMode, $transform, $orientation, $color)) $bitmapType
    } else {
        $bitmap = Get-WinRtResult ($decoder.GetSoftwareBitmapAsync($pixelFormat, $alphaMode)) $bitmapType
    }
    $results = @{}
    foreach ($language in $languages) { $results[$language.LanguageTag] = @(Read-Lines $bitmap $language) }
    $lines = $results[$LanguageTag]
    if ($LanguageTag -eq 'auto') {
        $english = @($results['en-US'] | Where-Object { $_ })
        $chinese = @($results['zh-Hans-CN'] | Where-Object { $_ })
        $hanLines = @($chinese | Where-Object { $_.Text -match '[\u3400-\u9fff]' })
        if ((($chinese.Text -join '') -replace '[ \t]', '') -match '[\u3400-\u9fff]{2}') {
            $lines = foreach ($line in $chinese) {
                $candidate = $english | Where-Object {
                    [Math]::Abs($_.CenterY - $line.CenterY) -lt $line.Height / 2 -and
                    [Math]::Abs($_.Left - $line.Left) -lt $line.Height
                } | Select-Object -First 1
                if ($candidate -and $line.Text -notmatch '[\u3400-\u9fff]') { $candidate } else { $line }
            }
            $lines = Add-MissingLines $lines $english
        } elseif (-not $english) {
            $lines = $chinese
        } elseif ((($hanLines.Text -join '') -replace '[^\u3400-\u9fff]', '').Length -ge 2) {
            $lines = Add-MissingLines $english $hanLines
        } else {
            $lines = $english
        }
    }
    $text = ($lines | ForEach-Object Text) -join [Environment]::NewLine
    $text = $text -replace '(?<=[\u3400-\u9fff])[ \t]+(?=[\u3400-\u9fff])', ''
    $wide = '\u3001\u3002\u300a-\u3011\uff01\uff08\uff09\uff0c\uff1a\uff1b\uff1f'
    [Console]::Write(($text -replace "[ \t]+(?=[$wide])|(?<=[$wide])[ \t]+", ''))
} catch {
    [Console]::Write($_.Exception.Message)
    exit 1
} finally {
    if ($bitmap) { $bitmap.Dispose() }
    $png.Dispose()
}
