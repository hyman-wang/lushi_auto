using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace HSArriverTurbo
{
    /// <summary>
    /// HSArriver-Turbo 单文件启动器（负载分段布局 HSATZIP3）。
    ///
    /// exe 尾部依次是 python.zip + app.zip + 56 字节页脚：
    /// [pyOffset:8][pyLen:8][指纹:16 ASCII][appOffset:8][appLen:8]["HSATZIP3"]
    /// 两段解压到**不同目录**，升级时只有小的一段需要重解压（home 默认 D:\HSArriverTurbo，
    /// 可用 --home / HSARRIVER_HOME 覆盖）：
    ///   python 段（~600MB，依赖不变则内容指纹不变）→ home\python-<指纹>\，跨版本复用；
    ///   app 段（~20MB，每个版本都变）→ home\app-<版本>\。
    /// 用户数据不再进版本目录：启动器设 HSARRIVER_DATA 指向固定 data 目录，
    /// config.py 在那里读写/迁移 ui_config.json，升级不丢设置。
    /// 解压期间显示一个置顶进度窗 —— winexe 没有控制台，没它就是"点了没反应"。
    /// </summary>
    internal static class Program
    {
        private const string ZipMagic = "HSATZIP3";
        private const int FingerprintLength = 16;
        // 页脚内各字段的绝对偏移（与 build-exe.ps1 的写入顺序一一对应）：
        // [pyOffset:8][pyLen:8][指纹:16][appOffset:8][appLen:8]["HSATZIP3"]
        private const int PyOffsetAt = 0;
        private const int PyLenAt = 8;
        private const int FpAt = 16;
        private const int AppOffsetAt = 32;
        private const int AppLenAt = 40;
        private const int FooterBytes = 48; // magic 之前的字段总长
        private const string Version = BuildInfo.Version;

        [STAThread]
        private static int Main(string[] rawArgs)
        {
            var args = new List<string>(rawArgs);
            bool noElevate = args.Remove("--no-elevate");
            bool reset = args.Remove("--reset");
            bool extractOnly = args.Remove("--extract-only");
            bool noLaunch = args.Remove("--no-launch");
            args.Remove("--elevated");

            // 开机自证（exe 旁，最先执行）：winexe 没控制台、home 可能解析到别处，
            // 出问题时这一行是唯一可靠的"它到底跑没跑、以谁的身份跑"证据。
            string bootExePath = null;
            try
            {
                bootExePath = Process.GetCurrentProcess().MainModule.FileName;
                string bootLine = DateTime.Now.ToString("HH:mm:ss.fff")
                    + " boot v" + Version
                    + " args=[" + string.Join("|", rawArgs) + "]"
                    + " user=" + WindowsIdentity.GetCurrent().Name
                    + " lappdata=" + Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                    + " envLA=" + Environment.GetEnvironmentVariable("LOCALAPPDATA");
                Console.WriteLine("[boot] " + bootLine);
                File.AppendAllText(
                    Path.GetDirectoryName(bootExePath) + Path.DirectorySeparatorChar + "launcher_boot.txt",
                    bootLine + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception)
            {
            }

            // 便携模式：--home <目录> 或环境变量 HSARRIVER_HOME 指定解压位置。
            string home = Environment.GetEnvironmentVariable("HSARRIVER_HOME");
            int homeIndex = args.IndexOf("--home");
            if (homeIndex >= 0)
            {
                if (homeIndex + 1 >= args.Count)
                {
                    ShowError("--home 需要一个目录参数。");
                    return 2;
                }
                home = args[homeIndex + 1];
                args.RemoveRange(homeIndex, 2);
            }

            string exePath = Process.GetCurrentProcess().MainModule.FileName;

            if (!noElevate && !extractOnly && !IsAdministrator())
            {
                // 本项目的自动点击依赖管理员令牌；静默失败比弹一次 UAC 更糟。
                if (TryElevate(exePath, rawArgs))
                {
                    return 0;
                }
                ShowMessage("未获得管理员权限：将以普通权限启动，自动点击可能无效。\n"
                            + "需要点击功能时，请右键选择「以管理员身份运行」。", 0x30);
            }

            try
            {
                if (string.IsNullOrEmpty(home))
                {
                    home = DefaultHome();
                }
                home = Path.GetFullPath(home);
            }
            catch (Exception homeEx)
            {
                ShowError("[x] 启动失败：" + homeEx.Message);
                return 1;
            }

            // 启动器诊断日志：winexe 没有控制台，出问题只能靠这里（追加写，很小）。
            try
            {
                Directory.CreateDirectory(home);
            }
            catch (Exception)
            {
            }
            _logPath = Path.Combine(home, "launcher.log");
            Log("启动器 " + Version + "  args=" + string.Join(" ", args)
                + "  admin=" + IsAdministrator());

            try
            {
                long pyOffset, pyLength, appOffset, appLength;
                string pyFingerprint;
                using (var file = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (file.Length < 64)
                    {
                        throw new InvalidDataException("exe 文件不完整。");
                    }
                    LocatePayload(file, out pyOffset, out pyLength,
                                  out pyFingerprint, out appOffset, out appLength);
                }
                Log("页脚解析成功：pyOffset=" + pyOffset + " pyLen=" + pyLength
                    + " fp=" + pyFingerprint + " appOffset=" + appOffset
                    + " appLen=" + appLength);

                if (reset)
                {
                    Console.WriteLine("正在删除旧的运行环境...");
                    if (Directory.Exists(Path.Combine(home, "app-" + Version)))
                    {
                        Directory.Delete(Path.Combine(home, "app-" + Version), true);
                    }
                    if (Directory.Exists(Path.Combine(home, "python-" + pyFingerprint)))
                    {
                        Directory.Delete(Path.Combine(home, "python-" + pyFingerprint), true);
                    }
                }

                // python 段目录名用页脚里的内容指纹（不是版本号）：依赖不变 → 指纹不变
                // → 升级新 exe 直接复用已解压的 ~600MB，不再重解压。
                string pyDir = Path.Combine(home, "python-" + pyFingerprint);
                string appDir = Path.Combine(home, "app-" + Version);
                string pythonExe = Path.Combine(pyDir, "python", "python.exe");
                string pythonwExe = Path.Combine(pyDir, "python", "pythonw.exe");
                string appRoot = Path.Combine(appDir, "app");
                string entryScript = Path.Combine(appRoot, "web_ui.py");
                string dataDir = Path.Combine(home, "data");

                bool pyReadyOnDisk = File.Exists(Path.Combine(pyDir, ".ready"))
                                     && File.Exists(pythonExe);
                bool appReadyOnDisk = File.Exists(Path.Combine(appDir, ".ready"))
                                      && File.Exists(entryScript);
                Log("复用判定：python ready=" + pyReadyOnDisk
                    + "（" + pyDir + "）  app ready=" + appReadyOnDisk
                    + "（" + appDir + "）");

                if (!pyReadyOnDisk)
                {
                    Log("开始解压 python 段 → " + pyDir);
                    ExtractSegment("正在准备 Python 运行环境（首次 1-3 分钟，之后跨版本共用）",
                                   exePath, pyOffset, pyLength, pyDir,
                                   "fingerprint=" + pyFingerprint +
                                   "\npayload=" + pyLength + "\n");
                    Log("python 段解压完成");
                }
                if (!appReadyOnDisk)
                {
                    Log("开始解压 app 段 → " + appDir);
                    ExtractSegment("正在更新程序文件（很快）",
                                   exePath, appOffset, appLength, appDir,
                                   "version=" + Version + "\npayload=" + appLength + "\n");
                    Log("app 段解压完成");
                }

                if (extractOnly || noLaunch)
                {
                    Log("extractOnly/noLaunch：到此为止。");
                    return 0;
                }

                Log("启动应用：entry=" + entryScript + "  data=" + dataDir);
                StartApplication(pythonExe, pythonwExe, entryScript, appRoot, dataDir, args);
                return 0;
            }
            catch (Exception ex)
            {
                Log("启动失败：" + ex);
                Console.WriteLine("[error] " + ex);
                // 兜底落盘：万一 home 里的日志写不进去（极端环境），错误至少落在
                // exe 旁边 —— winexe 没控制台，这个异常不落盘就彻底没人看得见。
                try
                {
                    File.AppendAllText(
                        Path.GetDirectoryName(exePath) + Path.DirectorySeparatorChar
                        + "launcher_error.txt",
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + ex + Environment.NewLine,
                        Encoding.UTF8);
                }
                catch (Exception)
                {
                }
                ShowError("[x] 启动失败：" + ex.Message);
                return 1;
            }
        }

        // ---------------------------------------------------------------- 日志
        private static string _logPath;

        private static void Log(string message)
        {
            if (string.IsNullOrEmpty(_logPath))
            {
                return;
            }
            try
            {
                File.AppendAllText(
                    _logPath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message
                    + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch (Exception)
            {
                // 日志写不进去不影响主流程。
            }
        }

        // ---------------------------------------------------------------- 页脚
        /// <summary>
        /// 页脚固定 56 字节：[pyOffset:8][pyLen:8][指纹:16][appOffset:8][appLen:8]["HSATZIP3"]。
        /// Authenticode 签名表会追加在页脚**之后**，所以不能只读末尾固定长度，
        /// 而是从尾部往回扫描 magic；找到后校验两段 offset 的 PK zip 头与指纹合法性。
        /// </summary>
        private static void LocatePayload(
            FileStream file, out long pyOffset, out long pyLength,
            out string pyFingerprint, out long appOffset, out long appLength)
        {
            long searchLength = Math.Min(file.Length, 4L * 1024 * 1024);
            var buffer = new byte[(int)searchLength];
            file.Seek(file.Length - searchLength, SeekOrigin.Begin);
            ReadExact(file, buffer, buffer.Length);

            byte[] magic = Encoding.ASCII.GetBytes(ZipMagic);
            for (int i = buffer.Length - magic.Length; i >= FooterBytes; i--)
            {
                bool match = true;
                for (int j = 0; j < magic.Length; j++)
                {
                    if (buffer[i + j] != magic[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (!match)
                {
                    continue;
                }

                int footer = i - FooterBytes;
                long footerPosition = file.Length - searchLength + footer;
                long py = BitConverter.ToInt64(buffer, footer + PyOffsetAt);
                long pyLen = BitConverter.ToInt64(buffer, footer + PyLenAt);
                string fingerprint = Encoding.ASCII.GetString(
                    buffer, footer + FpAt, FingerprintLength).Trim();
                long app = BitConverter.ToInt64(buffer, footer + AppOffsetAt);
                long appLen = BitConverter.ToInt64(buffer, footer + AppLenAt);

                if (py < 0 || pyLen <= 0 || py + pyLen != app || appLen <= 0
                    || app + appLen > footerPosition
                    || fingerprint.Length != FingerprintLength)
                {
                    continue;
                }
                if (!LooksLikeZip(file, py) || !LooksLikeZip(file, app))
                {
                    continue;
                }

                pyOffset = py;
                pyLength = pyLen;
                pyFingerprint = fingerprint.ToLowerInvariant();
                appOffset = app;
                appLength = appLen;
                return;
            }

            throw new InvalidDataException(
                "找不到内置运行环境（exe 可能被截断，或复制时没有传完整）。");
        }

        private static bool LooksLikeZip(FileStream file, long offset)
        {
            long restore = file.Position;
            try
            {
                var header = new byte[4];
                file.Seek(offset, SeekOrigin.Begin);
                ReadExact(file, header, header.Length);
                return header[0] == 0x50 && header[1] == 0x4B
                    && header[2] == 0x03 && header[3] == 0x04;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                file.Seek(restore, SeekOrigin.Begin);
            }
        }

        /// <summary>
        /// 便携版默认根目录：**只用 D 盘**，不可用时直接报错，不回退 C 盘。
        ///
        /// 本机实测：C:\Users\&lt;用户&gt;\AppData\Local 下便携版 exe 的写入会被
        /// 环境策略拒绝（0x80070005）。用户明确要求运行环境全部落 D 盘，
        /// 所以这里不再做静默回退 —— 失败就报清楚，避免又跑回 C 盘。
        /// 需要换位置时用 --home 参数或 HSARRIVER_HOME 环境变量覆盖。
        /// </summary>
        private static string DefaultHome()
        {
            string preferred = @"D:\HSArriverTurbo";
            try
            {
                Directory.CreateDirectory(preferred);
                string probe = Path.Combine(preferred, ".write_probe");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return preferred;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "无法使用 D:\\HSArriverTurbo（" + ex.Message + "）。\n\n"
                    + "请确认 D 盘存在且可写，或用 --home <目录> 指定其他位置。",
                    ex);
            }
        }

        // ---------------------------------------------------------------- 解压
        /// <summary>
        /// 解压一段 zip 负载到 target（带置顶进度窗；winexe 无控制台，进度必须可见）。
        /// 流程：staging 目录逐文件解压 → 写 .ready → 原子换名，失败不留半成品。
        /// </summary>
        private static void ExtractSegment(
            string what, string exePath, long zipOffset, long zipLength,
            string target, string readyContent)
        {
            Exception error = null;
            var form = TryCreateProgressForm(what);
            if (form == null)
            {
                // WinForms 不可用（极端情况）：照常解压，只是没有进度窗。
                ExtractSegmentCore(exePath, zipOffset, zipLength, target,
                                   readyContent, null, null);
                return;
            }

            // 提前创建句柄：Application.Run 里才会 Show，但 worker 线程一启动
            // 就可能 BeginInvoke —— 没句柄会抛异常吞掉进度（甚至关不掉窗口）。
            try
            {
                var forceHandleCreation = form.Handle;
            }
            catch (Exception)
            {
                ExtractSegmentCore(exePath, zipOffset, zipLength, target,
                                   readyContent, null, null);
                return;
            }

            var worker = new Thread(delegate()
            {
                try
                {
                    ExtractSegmentCore(exePath, zipOffset, zipLength, target,
                                       readyContent,
                                       new Action<int>(form.ReportPercent),
                                       new Action<string>(form.ReportDetail));
                }
                catch (Exception ex)
                {
                    error = ex;
                    // 诊断：ExtractSegment 外层 throw error 会重置堆栈，
                    // 这里先把完整堆栈落到 exe 同目录（AppData 写不进去时的唯一线索）。
                    try
                    {
                        File.AppendAllText(
                            Path.GetDirectoryName(exePath) + Path.DirectorySeparatorChar + "launcher_diag.txt",
                            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + ex + Environment.NewLine,
                            Encoding.UTF8);
                    }
                    catch (Exception)
                    {
                    }
                }
                finally
                {
                    form.CloseFromWorker();
                }
            });
            worker.IsBackground = true;
            worker.Start();
            Application.Run(form);
            worker.Join(5000);
            if (error != null)
            {
                throw error;
            }
        }

        private static void ExtractSegmentCore(
            string exePath, long zipOffset, long zipLength, string target,
            string readyContent, Action<int> reportPercent, Action<string> reportDetail)
        {
            using (var file = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                string staging = target + ".new";
                try
                {
                    if (Directory.Exists(staging))
                    {
                        Directory.Delete(staging, true);
                    }
                    Directory.CreateDirectory(staging);
                }
                catch (Exception createEx)
                {
                    string parent = Path.GetDirectoryName(staging);
                    DiagNote(exePath,
                        "staging 创建失败：" + staging
                        + "  HResult=0x" + createEx.HResult.ToString("X8")
                        + "  user=" + WindowsIdentity.GetCurrent().Name
                        + "  admin=" + IsAdministrator()
                        + "  parentExists=" + Directory.Exists(parent)
                        + "  parentWritable=" + ProbeWritable(parent));
                    throw;
                }

                if (reportDetail != null)
                {
                    reportDetail(target);
                }

                long total = 0;
                using (var sub = new SubStream(file, zipOffset, zipLength))
                using (var archive = new ZipArchive(sub, ZipArchiveMode.Read))
                {
                    foreach (var entry in archive.Entries)
                    {
                        total += entry.Length;
                    }

                    string stagingRoot = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                    try
                    {
                        var drive = new DriveInfo(Path.GetPathRoot(stagingRoot));
                        if (drive.AvailableFreeSpace < total + (200L * 1024 * 1024))
                        {
                            throw new IOException(
                                "磁盘空间不足：需要约 " + ToMb(total + 200L * 1024 * 1024) + " MB。");
                        }
                    }
                    catch (ArgumentException)
                    {
                        // 网络盘等取不到空间信息时直接尝试解压。
                    }

                    long done = 0;
                    int lastPercent = -1;
                    var watch = Stopwatch.StartNew();

                    foreach (var entry in archive.Entries)
                    {
                        string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                        string destination = Path.GetFullPath(Path.Combine(staging, relative));
                        if (!destination.StartsWith(stagingRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException("压缩包内路径非法：" + entry.FullName);
                        }

                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            Directory.CreateDirectory(destination);
                            continue;
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(destination));
                        using (Stream source = entry.Open())
                        using (var output = new FileStream(
                                   destination, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                        {
                            source.CopyTo(output);
                        }

                        done += entry.Length;
                        if (watch.ElapsedMilliseconds >= 400)
                        {
                            int percent = (int)(done * 100 / Math.Max(1L, total));
                            if (percent != lastPercent)
                            {
                                lastPercent = percent;
                                if (reportPercent != null)
                                {
                                    reportPercent(percent);
                                }
                            }
                            watch.Restart();
                        }
                    }
                }

                File.WriteAllText(Path.Combine(staging, ".ready"), readyContent);

                if (Directory.Exists(target))
                {
                    Directory.Delete(target, true);
                }
                Directory.Move(staging, target);
            }
        }

        // ---------------------------------------------------------------- 进度窗
        private sealed class ProgressForm : Form
        {
            private readonly Label _caption;
            private readonly Label _detail;
            private readonly ProgressBar _bar;
            private int _lastPercent;

            public ProgressForm(string caption)
            {
                // 解压通常 1-3 分钟且不可中断：ControlBox=false 防止解到一半被关掉
                // （staging 会清掉重来，但用户会以为"坏了"）。置顶保证看得见。
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MinimizeBox = false;
                MaximizeBox = false;
                ControlBox = false;
                TopMost = true;
                StartPosition = FormStartPosition.CenterScreen;
                ShowInTaskbar = true;
                Text = "HSArriver-Turbo";
                ClientSize = new Size(460, 132);

                _caption = new Label();
                _caption.Text = caption;
                _caption.Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold);
                _caption.Location = new Point(16, 14);
                _caption.AutoSize = true;
                Controls.Add(_caption);

                _bar = new ProgressBar();
                _bar.Style = ProgressBarStyle.Marquee;
                _bar.Location = new Point(16, 52);
                _bar.Size = new Size(428, 18);
                Controls.Add(_bar);

                _detail = new Label();
                _detail.Text = "";
                _detail.Font = new Font("Microsoft YaHei UI", 9F);
                _detail.ForeColor = SystemColors.GrayText;
                _detail.Location = new Point(16, 84);
                _detail.Size = new Size(430, 34);
                _detail.AutoEllipsis = true;
                Controls.Add(_detail);
            }

            public void ReportPercent(int percent)
            {
                if (percent == _lastPercent)
                {
                    return;
                }
                _lastPercent = percent;
                BeginInvoke(new Action(delegate()
                {
                    try
                    {
                        _bar.Style = ProgressBarStyle.Continuous;
                        _bar.Value = Math.Max(0, Math.Min(100, percent));
                    }
                    catch (Exception)
                    {
                        // 句柄已释放（窗口正在关）：进度更新没人看，忽略。
                    }
                }));
            }

            public void ReportDetail(string text)
            {
                BeginInvoke(new Action(delegate()
                {
                    try
                    {
                        _detail.Text = text;
                    }
                    catch (Exception)
                    {
                    }
                }));
            }

            public void CloseFromWorker()
            {
                try
                {
                    BeginInvoke(new Action(Close));
                }
                catch (Exception)
                {
                    // 主窗体已不在：无需关闭。
                }
            }
        }

        private static ProgressForm TryCreateProgressForm(string what)
        {
            try
            {
                return new ProgressForm(what);
            }
            catch (Exception)
            {
                // 高 DPI / 主题 DLL 缺失等极端环境下 WinForms 建不起来：
                // 不让进度窗挡住解压本身。
                return null;
            }
        }

        // ---------------------------------------------------------------- 启动
        private static void StartApplication(
            string pythonExe, string pythonwExe, string entryScript,
            string appRoot, string dataDir, List<string> args)
        {
            // Prefer pythonw.exe: it has no console window. Redirect its stdout/
            // stderr to app\log\console.log, otherwise print() in web_ui would
            // have nowhere to go.
            string interpreter = File.Exists(pythonwExe) ? pythonwExe : pythonExe;
            string logPath = Path.Combine(appRoot, "log", "console.log");
            Directory.CreateDirectory(Path.GetDirectoryName(logPath));

            // 直接启动解释器，不经 cmd 包装：pythonw.exe 是 GUI 子系统程序，
            // `cmd /c pythonw ...` 里 cmd 不会等它，2.5 秒后必然「已退出」，
            // 于是每次启动都误弹「控制台启动失败」（而服务其实正跑着）。
            var argumentLine = new StringBuilder(Quote(entryScript));
            foreach (string argument in args)
            {
                argumentLine.Append(' ');
                argumentLine.Append(Quote(argument));
            }

            var start = new ProcessStartInfo();
            start.FileName = interpreter;
            start.Arguments = argumentLine.ToString();
            start.WorkingDirectory = appRoot;
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.WindowStyle = ProcessWindowStyle.Hidden;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.EnvironmentVariables["HS_PORTABLE_ROOT"] = appRoot;
            // 固定用户数据目录：ui_config.json 等配置跨版本共用，升级不再丢设置
            // （config.py 读这个变量；开发模式不设 → 落在仓库目录）。
            try
            {
                Directory.CreateDirectory(dataDir);
                start.EnvironmentVariables["HSARRIVER_DATA"] = dataDir;
            }
            catch (Exception)
            {
                // 数据目录建不出来时也照常启动：config.py 会退回 app 目录。
            }

            var process = new Process();
            process.StartInfo = start;
            // 必须显式 FileShare.ReadWrite：StreamWriter(path, append, encoding) 用的是
            // FileShare.Read，第一个实例的 pythonw 会继承这个句柄并长期持有 —— 于是
            // 「再次启动」时打开 console.log 直接 UnauthorizedAccessException，
            // 启动器返回 1（计划任务显示 0x1），看起来像路径错了。
            StreamWriter logWriter;
            try
            {
                logWriter = OpenLogWriter(logPath);
            }
            catch (Exception)
            {
                // 连共享写都打不开（ACL/杀软占用）：换本次启动专用日志名，绝不让启动失败。
                logPath = Path.Combine(
                    Path.GetDirectoryName(logPath),
                    "console-" + DateTime.Now.ToString("HHmmss") + ".log");
                logWriter = OpenLogWriter(logPath);
            }
            process.OutputDataReceived += (s, e) => { if (e.Data != null) logWriter.WriteLine(e.Data); };
            process.ErrorDataReceived += (s, e) => { if (e.Data != null) logWriter.WriteLine(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // 只有「真的以非 0 退出」才算启动失败：正常启动的进程会一直活着，
            // 单实例聚焦已有窗口后正常退出也是 0。
            if (process.WaitForExit(2500) && process.ExitCode != 0)
            {
                ShowError("控制台启动失败（exit " + process.ExitCode + "）。\n\n"
                          + "日志：" + logPath);
            }
        }

        /// <summary>
        /// 以「允许别人同时写」的方式打开日志：子进程会继承这个句柄，
        /// 用 FileShare.Read 的话第二个实例就再也打不开了。
        /// </summary>
        private static StreamWriter OpenLogWriter(string path)
        {
            var stream = new FileStream(
                path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            return new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        }

        /// <summary>诊断：写到 exe 同目录（AppData 写不进去时这是唯一可靠的落点）。</summary>
        private static void DiagNote(string exePath, string text)
        {
            try
            {
                File.AppendAllText(
                    Path.GetDirectoryName(exePath) + Path.DirectorySeparatorChar
                    + "launcher_diag.txt",
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text
                    + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>诊断：在指定目录试写一个临时文件，返回 yes / no(HResult)。</summary>
        private static string ProbeWritable(string dir)
        {
            try
            {
                string probe = Path.Combine(
                    dir, "_probe_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return "yes";
            }
            catch (Exception ex)
            {
                return "no(0x" + ex.HResult.ToString("X8") + ")";
            }
        }

        // ---------------------------------------------------------------- 提权
        private static bool IsAdministrator()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        private static bool TryElevate(string exePath, string[] rawArgs)
        {
            var commandLine = new StringBuilder();
            foreach (string argument in rawArgs)
            {
                if (commandLine.Length > 0)
                {
                    commandLine.Append(' ');
                }
                commandLine.Append(Quote(argument));
            }
            commandLine.Append(" --elevated --no-elevate");

            var start = new ProcessStartInfo();
            start.FileName = exePath;
            start.Arguments = commandLine.ToString();
            start.UseShellExecute = true;
            start.Verb = "runas";
            try
            {
                Process.Start(start);
                return true;
            }
            catch (Exception)
            {
                // 用户点了「否」或系统不允许提权：降级为普通权限继续。
                return false;
            }
        }

        // ---------------------------------------------------------------- 工具
        private static string Quote(string value)
        {
            if (value.Length > 0 && value.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
            {
                return value;
            }
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private static string ToMb(long bytes)
        {
            return (bytes / (1024L * 1024L)).ToString();
        }

        private static void ReadExact(Stream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0)
                {
                    throw new EndOfStreamException("读取 exe 尾部失败。");
                }
                offset += read;
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBox(
            IntPtr hWnd, string text, string caption, uint type);

        private static void ShowMessage(string text, uint type)
        {
            MessageBox(IntPtr.Zero, text, "HSArriver-Turbo", type);
        }

        private static void ShowError(string text)
        {
            ShowMessage(text, 0x10);
        }

        /// <summary>只暴露 exe 内某段 zip 的只读、可寻址视图。</summary>
        private sealed class SubStream : Stream
        {
            private readonly Stream _base;
            private readonly long _start;
            private readonly long _length;
            private long _position;

            public SubStream(Stream baseStream, long start, long length)
            {
                _base = baseStream;
                _start = start;
                _length = length;
                _position = 0;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return true; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { return _length; } }

            public override long Position
            {
                get { return _position; }
                set { _position = value; }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                long remaining = _length - _position;
                if (remaining <= 0)
                {
                    return 0;
                }
                if (count > remaining)
                {
                    count = (int)remaining;
                }
                _base.Seek(_start + _position, SeekOrigin.Begin);
                int read = _base.Read(buffer, offset, count);
                _position += read;
                return read;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                long newPosition;
                switch (origin)
                {
                    case SeekOrigin.Begin:
                        newPosition = offset;
                        break;
                    case SeekOrigin.Current:
                        newPosition = _position + offset;
                        break;
                    default:
                        newPosition = _length + offset;
                        break;
                }
                _position = newPosition;
                return _position;
            }

            public override void Flush()
            {
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }
    }
}
