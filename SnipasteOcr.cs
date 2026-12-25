using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class SnipasteOcr
{
    private const string AppName = "Snipaste 截图识字";
    private const int TranslationByteLimit = 500;
    private const int OcrTimeout = 30000;
    private static Icon appIcon;

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    [STAThread]
    private static void Main(string[] args)
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
        catch (EntryPointNotFoundException) { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        try
        {
            appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
            if (args.Length == 1 && args[0] == "--hotkey")
            {
                RunHotkey();
                return;
            }
            if (args.Length == 1 && args[0] == "--settings")
            {
                EditSettings(null, LoadSettings());
                return;
            }
            if (args.Length == 0 && !ClipboardHotkey.IsRunning)
            {
                // 直接双击程序时也留在托盘；剪贴板里没有图片就只启动托盘。
                Process.Start(Application.ExecutablePath, "--hotkey").Dispose();
                if (!Clipboard.ContainsImage()) return;
            }
            byte[] png;
            using (Image image = args.Length == 1 ? Image.FromFile(args[0]) : Clipboard.GetImage())
            using (var buffer = new MemoryStream())
            {
                if (image == null)
                    throw new InvalidOperationException("请先把截图复制到剪贴板，再按识字快捷键。");
                image.Save(buffer, ImageFormat.Png);
                png = buffer.ToArray();
            }
            ShowText(png);
        }
        catch (Exception error)
        {
            ShowMessage(error.Message);
        }
    }

    private static void ShowMessage(string text)
    {
        using (var owner = new Form { TopMost = true })
            MessageBox.Show(owner, text, AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static void RunHotkey()
    {
        if (ClipboardHotkey.IsRunning)
        {
            ShowMessage("截图识字已经在托盘运行，不用重复启动。");
            return;
        }
        var preferences = LoadSettings();
        string warning = settingsWarning;
        ClipboardHotkey hotkey = null;
        while (hotkey == null)
        {
            try { hotkey = new ClipboardHotkey(preferences.Hotkey); }
            catch (InvalidOperationException error)
            {
                ShowMessage(error.Message + "\r\n接下来会打开设置，请换一个快捷键。");
                var updated = EditSettings(null, preferences, 2);
                if (ReferenceEquals(updated, preferences)) return;
                preferences = updated;
            }
        }
        using (hotkey)
        using (var menu = new ContextMenuStrip())
        using (var tray = new NotifyIcon { Icon = appIcon, ContextMenuStrip = menu, Visible = true })
        {
            Action showKeys = () => tray.Text = AppName + "（" + KeyName(hotkey.Current) + "）";
            Action openSettings = () => Process.Start(Application.ExecutablePath, "--settings").Dispose();
            hotkey.Changed += showKeys;
            showKeys();
            menu.Items.Add("识别剪贴板图片", null, (sender, args) => Process.Start(Application.ExecutablePath).Dispose());
            menu.Items.Add("设置", null, (sender, args) => openSettings());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, (sender, args) => Application.ExitThread());
            tray.DoubleClick += (sender, args) => openSettings();
            tray.ShowBalloonTip(3000, AppName, warning ?? "已在托盘运行。复制截图后按 " + KeyName(hotkey.Current) + " 识字。",
                warning == null ? ToolTipIcon.None : ToolTipIcon.Warning);
            Application.Run();
        }
    }

    private static string KeyName(int keys)
    {
        return new KeysConverter().ConvertToInvariantString((Keys)keys);
    }

    private sealed class ClipboardHotkey : NativeWindow, IDisposable
    {
        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr window, int id);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string title);
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessageTimeout(IntPtr window, int message, IntPtr value, IntPtr unused,
            uint flags, uint timeout, out IntPtr result);

        private const int HotkeyMessage = 0x0312;
        private const int ChangeMessage = 0x8001;
        private static readonly IntPtr MessageWindows = new IntPtr(-3);
        private static string WindowTitle { get { return Application.ExecutablePath + " Hotkey"; } }
        private int registeredId;
        private int registeredKeys;

        public event Action Changed;
        public int Current { get { return registeredKeys; } }
        public static bool IsRunning { get { return FindRunning() != IntPtr.Zero; } }

        private static IntPtr FindRunning()
        {
            return FindWindowEx(MessageWindows, IntPtr.Zero, null, WindowTitle);
        }

        public ClipboardHotkey(int keys)
        {
            CreateHandle(new CreateParams { Parent = MessageWindows, Caption = WindowTitle });
            if (Register(keys))
                return;
            DestroyHandle();
            throw new InvalidOperationException(Conflict(keys));
        }

        private static string Conflict(int keys)
        {
            return KeyName(keys) + " 已被其他程序占用，请选择其他快捷键。";
        }

        public static void Apply(int keys)
        {
            IntPtr window = FindRunning();
            if (window == IntPtr.Zero)
            {
                // 托盘没有运行，临时注册一次，提前发现冲突。
                using (new ClipboardHotkey(keys)) { }
                return;
            }
            IntPtr accepted;
            if (SendMessageTimeout(window, ChangeMessage, new IntPtr(keys), IntPtr.Zero, 2, 3000, out accepted) == IntPtr.Zero)
                throw new InvalidOperationException("托盘程序没有响应，快捷键未更改。请退出托盘后重新启动。");
            if (accepted == IntPtr.Zero)
                throw new InvalidOperationException(Conflict(keys));
        }

        private bool Register(int keys)
        {
            if (registeredId != 0 && keys == registeredKeys) return true;
            int nextId = registeredId == 1 ? 2 : 1;
            uint modifiers = 0x4000; // MOD_NOREPEAT
            if ((keys & (int)Keys.Alt) != 0) modifiers |= 1;
            if ((keys & (int)Keys.Control) != 0) modifiers |= 2;
            if ((keys & (int)Keys.Shift) != 0) modifiers |= 4;
            if (!RegisterHotKey(Handle, nextId, modifiers, (uint)(keys & (int)Keys.KeyCode))) return false;
            if (registeredId != 0) UnregisterHotKey(Handle, registeredId);
            registeredId = nextId;
            registeredKeys = keys;
            if (Changed != null) Changed();
            return true;
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == ChangeMessage)
            {
                message.Result = Register(message.WParam.ToInt32()) ? new IntPtr(1) : IntPtr.Zero;
                return;
            }
            if (message.Msg == HotkeyMessage && message.WParam.ToInt32() == registeredId)
            {
                Process.Start(Application.ExecutablePath).Dispose();
                return;
            }
            base.WndProc(ref message);
        }

        public void Dispose()
        {
            UnregisterHotKey(Handle, registeredId);
            DestroyHandle();
        }
    }

    private static string Recognize(byte[] png, string language, CancellationToken cancel)
    {
        string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        string command;
        using (var script = new StreamReader(typeof(SnipasteOcr).Assembly.GetManifestResourceStream("SnipasteOcr.recognize.ps1")))
            command = "& {\r\n" + script.ReadToEnd() + "\r\n} -LanguageTag '" + language + "'";
        string encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        var start = new ProcessStartInfo(powershell, "-NoLogo -NoProfile -NonInteractive -EncodedCommand " + encodedCommand)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        using (var worker = Process.Start(start))
        {
            var output = worker.StandardOutput.ReadToEndAsync();
            var input = Task.Run(() =>
            {
                try
                {
                    using (Stream stream = worker.StandardInput.BaseStream)
                        stream.Write(png, 0, png.Length);
                }
                catch (IOException) { } // 子进程提前退出时，以退出码和输出为准。
            });
            bool finished;
            using (cancel.Register(() => Stop(worker)))
                finished = worker.WaitForExit(OcrTimeout);
            if (!finished) Stop(worker);
            Task.WaitAll(input, output);
            worker.WaitForExit();
            if (!finished)
                throw new InvalidOperationException("本机识字超时，请重试或缩小截图范围。");
            if (worker.ExitCode == 2)
                throw new InvalidOperationException("Windows 缺少" + (language == "en-US" ? "英语" : language == "auto" ? "中文和英语" : "简体中文")
                    + "识字组件，请在系统设置的「语言」里安装对应语言的光学字符识别。");
            if (worker.ExitCode != 0)
                throw new InvalidOperationException("本机识字失败。" + output.Result.Trim());
            return output.Result.TrimEnd();
        }
    }

    private static void Stop(Process worker)
    {
        try { worker.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static void ShowText(byte[] png)
    {
        var preferences = LoadSettings();
        string[] languages = { "auto", "en-US", "zh-Hans-CN" };
        var picker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130, Anchor = AnchorStyles.Left, AccessibleName = "识别语言" };
        picker.Items.AddRange(new[] { "自动（中英）", "英语", "简体中文" });
        picker.SelectedIndex = 0;
        var again = ActionButton("重新识别");
        var settings = ActionButton("设置");
        var translate = ActionButton("翻译", true);
        var copySource = ActionButton("复制原文");
        var copyResult = ActionButton("复制译文");

        var toolbar = Grid(6);
        toolbar.ColumnStyles[3] = new ColumnStyle(SizeType.Percent, 100);
        toolbar.Controls.Add(new Label { Text = "识别语言", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        toolbar.Controls.Add(picker, 1, 0);
        toolbar.Controls.Add(again, 2, 0);
        toolbar.Controls.Add(settings, 4, 0);
        toolbar.Controls.Add(translate, 5, 0);

        var textFont = new Font(SystemFonts.MessageBoxFont.FontFamily, 10.5f);
        var source = new TextBox { Font = textFont, HideSelection = false, AccessibleName = "识别原文" };
        var result = new TextBox { Font = textFont, ReadOnly = true, AccessibleName = "译文" };
        var sourceTitle = new Label { Text = "识别原文" };
        var resultTitle = new Label { Text = "译文" };
        var sourceSection = Section(sourceTitle, copySource, source);
        var resultSection = Section(resultTitle, copyResult, result);
        resultSection.Visible = false;
        var status = new Label { AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(3, 6, 3, 0) };

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12, 10, 12, 10) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(toolbar, 0, 0);
        layout.Controls.Add(sourceSection, 0, 1);
        layout.Controls.Add(resultSection, 0, 2);
        layout.Controls.Add(status, 0, 3);

        using (textFont)
        using (var form = new Form { Text = AppName, Icon = appIcon, Size = new Size(660, 440), MinimumSize = new Size(500, 340),
            StartPosition = FormStartPosition.CenterScreen, TopMost = true, KeyPreview = true, Font = SystemFonts.MessageBoxFont })
        using (var closed = new CancellationTokenSource())
        using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) })
        {
            ScaleForDpi(form, layout);
            form.ActiveControl = source;
            Action<string, bool> show = (text, failed) =>
            {
                status.Text = text;
                status.ForeColor = failed ? Color.Firebrick : SystemColors.GrayText;
            };
            Action<bool> setBusy = busy =>
            {
                picker.Enabled = !busy && !preferences.Ocr.UseModel;
                again.Enabled = settings.Enabled = translate.Enabled = !busy;
                source.ReadOnly = busy;
            };
            Action<bool> showResult = visible =>
            {
                layout.RowStyles[2].SizeType = visible ? SizeType.Percent : SizeType.Absolute;
                layout.RowStyles[2].Height = visible ? 100 : 0;
                resultSection.Visible = visible;
                resultTitle.Text = "译文";
            };
            int language = 0;
            Func<Task> recognize = async () =>
            {
                if (source.Modified && MessageBox.Show(form, "重新识别会覆盖你修改过的原文，要继续吗？", AppName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                {
                    picker.SelectedIndex = language;
                    return;
                }
                language = picker.SelectedIndex;
                try
                {
                    preferences = LoadSettings();
                    string warning = settingsWarning;
                    var ocr = preferences.Ocr;
                    setBusy(true);
                    show(ocr.UseModel ? "正在使用视觉模型识字…" : "正在本机识字…", false);
                    string tag = languages[language];
                    var reply = ocr.UseModel ? await Task.Run(() => RecognizeWithModel(client, ocr, png))
                        : new Reply { Text = await Task.Run(() => Recognize(png, tag, closed.Token)) };
                    if (form.IsDisposed) return;
                    source.Text = WindowsLines(reply.Text);
                    showResult(false);
                    if (warning != null) show(warning, true);
                    else if (reply.Truncated) show("内容太长，视觉模型只返回了一部分文字。", true);
                    else if (reply.Text.Length == 0) show("没有识别到文字。", false);
                    else show((ocr.UseModel ? "已由视觉模型识别，截图已发送。" : "已在本机识别。") + "点「翻译」会把文字发送到"
                        + (preferences.Translation.UseModel ? "翻译模型。" : " MyMemory。"), false);
                }
                catch (Exception error)
                {
                    if (!form.IsDisposed) show(Describe(error, "识字"), true);
                }
                finally
                {
                    if (!form.IsDisposed) setBusy(false);
                }
            };
            form.FormClosed += (sender, args) => closed.Cancel();
            form.KeyDown += (sender, args) =>
            {
                if (args.KeyCode == Keys.Escape && !picker.DroppedDown)
                    form.Close();
                var box = source.Focused ? source : result.Focused ? result : null;
                if (args.KeyData != (Keys.Control | Keys.A) || box == null) return;
                box.SelectAll();
                args.SuppressKeyPress = true;
            };
            source.TextChanged += (sender, args) => { if (resultSection.Visible) resultTitle.Text = "译文（原文已改动）"; };
            picker.SelectedIndexChanged += async (sender, args) => { if (picker.SelectedIndex != language) await recognize(); };
            again.Click += async (sender, args) => await recognize();
            Action<TextBox> copy = box =>
            {
                if (box.TextLength == 0) return;
                try
                {
                    Clipboard.SetText(box.Text);
                    show("已复制" + box.AccessibleName + "。", false);
                }
                catch (ExternalException) { show("剪贴板正被其他程序占用，请再试一次。", true); }
            };
            copySource.Click += (sender, args) => copy(source);
            copyResult.Click += (sender, args) => copy(result);
            settings.Click += (sender, args) =>
            {
                try
                {
                    var current = LoadSettings();
                    var updated = EditSettings(form, current);
                    if (ReferenceEquals(updated, current)) return;
                    preferences = updated;
                    setBusy(false);
                    bool changedOcr = updated.Ocr.UseModel != current.Ocr.UseModel || updated.Ocr.Address != current.Ocr.Address
                        || updated.Ocr.Model != current.Ocr.Model;
                    show(changedOcr ? "设置已保存。点「重新识别」可用新的识字服务。" : "设置已保存。", false);
                }
                catch (Exception error) { show(Describe(error, "读取设置"), true); }
            };
            translate.Click += async (sender, args) =>
            {
                string text = (source.SelectionLength > 0 ? source.SelectedText : source.Text).Trim();
                if (text.Length == 0)
                {
                    show("请先识别或输入要翻译的文字。", true);
                    return;
                }
                showResult(false);
                try
                {
                    preferences = LoadSettings();
                    int bytes = Encoding.UTF8.GetByteCount(text);
                    if (!preferences.Translation.UseModel && bytes > TranslationByteLimit)
                        throw new InvalidOperationException("免费接口单次最多 " + TranslationByteLimit + " 字节（约 166 个汉字），当前 "
                            + bytes + " 字节。请选中较短一段再翻译。");
                    Language from, to;
                    ResolveLanguages(preferences, text, out from, out to);
                    setBusy(true);
                    show("正在翻译为" + to.Label + "…", false);
                    var service = preferences.Translation;
                    var reply = service.UseModel ? await TranslateWithModel(client, service, text, from, to)
                        : new Reply { Text = await TranslateWithMyMemory(client, text, from, to) };
                    if (form.IsDisposed) return;
                    result.Text = WindowsLines(reply.Text);
                    showResult(true);
                    if (reply.Truncated) show("内容太长，模型只返回了一部分译文。", true);
                    else show("已翻译为" + to.Label + "。", false);
                }
                catch (Exception error)
                {
                    if (!form.IsDisposed) show(Describe(error, "翻译"), true);
                }
                finally
                {
                    if (!form.IsDisposed) setBusy(false);
                }
            };
            form.Shown += async (sender, args) => await recognize();
            Application.Run(form);
        }
    }

    // 控件加完后再启用缩放，窗口和控件才会一起按系统 DPI 放大。
    private static void ScaleForDpi(Form form, params Control[] children)
    {
        form.SuspendLayout();
        form.Controls.AddRange(children);
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.AutoScaleDimensions = new SizeF(96, 96);
        form.ResumeLayout(true);
    }

    private static TableLayoutPanel Grid(int columns)
    {
        var grid = new TableLayoutPanel { ColumnCount = columns, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        for (int i = 0; i < columns; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        return grid;
    }

    private static Button ActionButton(string text, bool primary = false)
    {
        var button = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(8, 0, 8, 0), Anchor = AnchorStyles.None };
        if (SystemInformation.HighContrast) return button;
        button.FlatStyle = FlatStyle.Flat;
        var accent = Color.FromArgb(37, 99, 235);
        Action paint = () =>
        {
            bool filled = primary && button.Enabled;
            button.BackColor = filled ? accent : Color.White;
            button.ForeColor = filled ? Color.White : SystemColors.ControlText;
            button.FlatAppearance.BorderColor = filled ? accent : Color.FromArgb(205, 210, 218);
        };
        button.EnabledChanged += (sender, args) => paint();
        paint();
        return button;
    }

    private static TableLayoutPanel Section(Label title, Button copy, TextBox box)
    {
        var section = Grid(2);
        section.AutoSize = false;
        section.ColumnStyles[0] = new ColumnStyle(SizeType.Percent, 100);
        section.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        section.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        title.AutoSize = true;
        title.Anchor = AnchorStyles.Left;
        box.Multiline = true;
        box.ScrollBars = ScrollBars.Vertical;
        box.BorderStyle = BorderStyle.None;
        box.BackColor = SystemColors.Window;
        box.Dock = DockStyle.Fill;
        var page = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.Window, Padding = new Padding(8, 6, 0, 6) };
        page.Controls.Add(box);
        var frame = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.ControlDark, Padding = new Padding(1) };
        frame.Controls.Add(page);
        section.Controls.Add(title, 0, 0);
        section.Controls.Add(copy, 1, 0);
        section.Controls.Add(frame, 0, 1);
        section.SetColumnSpan(frame, 2);
        return section;
    }

    // 文本框只认 CRLF，模型返回的通常是 LF。
    private static string WindowsLines(string text)
    {
        return Regex.Replace(text, "\r\n|\r|\n", "\r\n");
    }

    private static string Describe(Exception error, string action)
    {
        if (error is InvalidOperationException) return error.Message;
        if (error is TaskCanceledException) return action + "超时，请稍后重试。";
        if (error is HttpRequestException) return "连接失败，请检查网络和接口地址。";
        if (error is ArgumentException) return "接口返回了无法识别的内容，请检查接口地址。";
        return action + "失败：" + error.Message;
    }

    private static InvalidOperationException HttpFailure(HttpStatusCode status)
    {
        int code = (int)status;
        string reason = code == 401 || code == 403 ? "密钥无效或没有权限"
            : code == 404 ? "找不到接口或模型，请检查地址和模型名"
            : code == 429 ? "请求太频繁或额度已用完，请稍后重试"
            : code >= 500 ? "服务暂时不可用，请稍后重试" : "请求被拒绝，请检查设置";
        return new InvalidOperationException(reason + "（HTTP " + code + "）。");
    }

    private static string DetectLanguage(string text)
    {
        if (Regex.IsMatch(text, @"[\u3040-\u30ff]")) return "ja";
        if (Regex.IsMatch(text, @"[\uac00-\ud7af]")) return "ko";
        int han = Regex.Matches(text, @"[\u3400-\u9fff]").Count;
        return han > 0 && han >= Regex.Matches(text, "[A-Za-z]+").Count ? "zh-CN" : "en";
    }

    private static void ResolveLanguages(Preferences preferences, string text, out Language source, out Language target)
    {
        source = GetLanguage(preferences.SourceLanguage);
        target = GetLanguage(preferences.TargetLanguage);
        string code = source.Code == "auto" ? DetectLanguage(text) : source.Code;
        if (target.Code == "auto") target = GetLanguage(code.StartsWith("zh-", StringComparison.Ordinal) ? "en" : "zh-CN");
        // 模型能自己判断原文语种，免费接口必须明确指定。
        if (!preferences.Translation.UseModel) source = GetLanguage(code);
        if (source.Code == target.Code)
            throw new InvalidOperationException("原文和目标语种都是" + target.Label + "，请在设置里换一个语种。");
    }

    private static async Task<string> TranslateWithMyMemory(HttpClient client, string text, Language source, Language target)
    {
        string url = "https://api.mymemory.translated.net/get?q=" + Uri.EscapeDataString(text)
            + "&langpair=" + Uri.EscapeDataString(source.Code + "|" + target.Code);
        using (var answer = await client.GetAsync(url))
        {
            if (!answer.IsSuccessStatusCode) throw HttpFailure(answer.StatusCode);
            var response = new JavaScriptSerializer().Deserialize<TranslationResponse>(await answer.Content.ReadAsStringAsync());
            string translated = response == null || response.responseData == null ? null : response.responseData.translatedText;
            if (response != null && response.responseStatus == 429
                || translated != null && translated.StartsWith("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("MyMemory 今天的免费额度已用完，请明天再试或改用翻译模型。");
            if (response == null || response.responseStatus != 200 || string.IsNullOrWhiteSpace(translated))
                throw new InvalidOperationException("MyMemory 没有返回可用译文。");
            return WebUtility.HtmlDecode(translated);
        }
    }

    public sealed class TranslationResponse
    {
        public int responseStatus { get; set; }
        public TranslationData responseData { get; set; }
    }

    public sealed class TranslationData
    {
        public string translatedText { get; set; }
    }
}
