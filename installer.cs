// Stem Player Setup: finds the graphics card, then downloads Python, the PyTorch build
// for that card and the model. The app's own files are embedded in this exe.
//
// Options, mostly for testing:
//   /silent           no window; the exit code is 0 when it worked
//   /portable         no shortcuts and no entry in Windows' list of installed apps
//   /dir=FOLDER       where to install
//   /build=cu128      skip detection; also cu126 or an AMD target such as gfx1100
//   /uninstall
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Management;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Stem Player Setup")]
[assembly: AssemblyProduct("Stem Player")]
[assembly: AssemblyVersion("1.4.0.0")]

class SetupError : Exception {
    public SetupError(string message) : base(message) { }
}

// Which PyTorch to install, and the card it is for.
class Gpu {
    public string Name, Build;

    public bool Amd { get { return Build.StartsWith("gfx"); } }
    public string Torch {
        get {
            if (Amd) return "torch[device-" + Build + "]==2.15.0+rocm10.2.0";
            return Build == "cu126" ? "torch==2.14.1+cu126" : "torch==2.11.0+cu128";
        }
    }

    // NVIDIA's build is one big file, so setup downloads it itself and can continue it.
    public string Wheel { get { return Torch.Replace("==", "-") + "-cp312-cp312-win_amd64.whl"; } }
    public string WheelUrl {
        get { return "https://download.pytorch.org/whl/" + Build + "/" + Wheel.Replace("+", "%2B"); }
    }
    public string WheelHash {
        get {
            return Build == "cu126" ? "97e3bc87ea74367518b740d912a7f5259c25a3c8115bf5916abee1d53ff115a4"
                                    : "7c78215c3af4f62e63f2b2e360f1722fc719b0853c7ac22666483d9810613a4c";
        }
    }
    // Bytes that count as progress: the wheel for NVIDIA, unpacked libraries for AMD.
    public long DownloadSize { get { return Amd ? 4600000000 : Build == "cu126" ? 2602768778 : 2753189216; } }

    // First match wins, so laptop chips that differ from their desktop namesake come first.
    static readonly string[,] Radeons = {
        { "7700S", "gfx1102" }, { "68[05]0M", "gfx1031" }, { "6[78]00S", "gfx1032" },
        { "90[78]0", "gfx1201" }, { "9060", "gfx1200" },
        { "7900", "gfx1100" }, { "7[78]00", "gfx1101" }, { "7[46][05]0", "gfx1102" },
        { "6[89][05]0", "gfx1030" }, { "67[05]0", "gfx1031" }, { "66[05]0", "gfx1032" },
        { "6[345]00", "gfx1034" },
    };

    public static string RadeonTarget(string name) {
        if (!Regex.IsMatch(name, @"Radeon.*\bRX\b", RegexOptions.IgnoreCase)) return null;
        for (int i = 0; i < Radeons.GetLength(0); i++)
            if (Regex.IsMatch(name, @"\b" + Radeons[i, 0])) return Radeons[i, 1];
        return null;
    }

    // Reads "name, driver version, compute capability" as printed by nvidia-smi.
    public static Gpu FromNvidia(string line) {
        string[] parts = line.Split(',').Select(p => p.Trim()).ToArray();
        if (parts.Length != 3) return null;
        Match driver = Regex.Match(parts[1], @"^(\d+)\.");
        Match chip = Regex.Match(parts[2], @"^(\d+)\.(\d+)$");
        if (!driver.Success || !chip.Success) return null;
        int level = int.Parse(chip.Groups[1].Value) * 10 + int.Parse(chip.Groups[2].Value);
        if (level < 50) return null;
        if (int.Parse(driver.Groups[1].Value) < 528)
            throw new SetupError("Your NVIDIA driver (" + parts[1] + ") is too old. Install the latest "
                + "driver from nvidia.com/drivers, restart, and run this setup again.");
        // The CUDA 12.8 build covers GTX 16 to RTX 50 (7.5 to 12.0), the 12.6 build older cards.
        return new Gpu { Name = parts[0], Build = level < 75 ? "cu126" : "cu128" };
    }

    public static Gpu Find() {
        var names = new List<string>();
        using (var search = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController"))
            foreach (ManagementObject card in search.Get()) names.Add(Convert.ToString(card["Name"]));

        if (names.Any(n => n.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0)) {
            string lines = "";
            try {
                lines = Setup.Run(Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
                    "--query-gpu=name,driver_version,compute_cap --format=csv,noheader", null);
            } catch (Exception error) { Setup.Log("nvidia-smi: " + error.Message); }
            foreach (string line in lines.Split('\n')) {
                Gpu gpu = FromNvidia(line);
                if (gpu != null) return gpu;
            }
        }
        foreach (string name in names) {
            string target = RadeonTarget(name);
            if (target != null) return new Gpu { Name = name, Build = target };
        }
        if (names.Any(n => n.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0))
            throw new SetupError("Your NVIDIA card couldn't be read. Install the latest driver from "
                + "nvidia.com/drivers, restart, and run this setup again.");
        throw new SetupError("Stem Player needs an NVIDIA GeForce card, or a Radeon RX 6000, 7000 or "
            + "9000 card.\n\nFound: " + (names.Count > 0 ? string.Join(", ", names) : "no graphics card"));
    }
}

class Setup {
    // uv 0.14.0 refuses AMD's rocm-sdk-core package, so test AMD before changing this version.
    const string UvUrl = "https://github.com/astral-sh/uv/releases/download/0.12.7/uv-x86_64-pc-windows-msvc.zip";
    const string UvHash = "bf1518af459a3915511a11fdc6e2f43ef9a2afa138b9d498eeb9642fe9d85218";
    const string ModelUrl = "https://huggingface.co/FractalSurfer/BS-RoFormer-SW-6stem/resolve/main/BS-Rofo-SW-Fixed.ckpt";
    const string ModelHash = "24e7d35ee9c64415673d3fd33e06a67cac2c103c5df6267ba1576459c775916e";
    const long ModelSize = 699412152, InstalledSize = 5300000000;
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\StemPlayer";
    static readonly string[] AppFiles = {
        "main.py", "server.py", "youtube.py", "sample.py", "roformer.py", "index.html", "player-worklet.js", "icon.ico" };

    public static readonly string LogFile = Path.Combine(Path.GetTempPath(), "Stem Player Setup.log");
    static readonly object logLock = new object();
    static Process child;

    public readonly string Folder;
    readonly string app, work, python;
    readonly Gpu gpu;
    readonly Action<string, double> report;  // message, and progress from 0 to 1 or below 0 if unknown
    long modelBytes, torchBytes;

    public Setup(string folder, Gpu gpu, Action<string, double> report) {
        Folder = folder;
        app = Path.Combine(folder, "app");
        work = Path.Combine(app, "setup");
        python = Path.Combine(app, "python");
        this.gpu = gpu;
        this.report = report;
    }

    public static string DefaultFolder {
        get {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "Stem Player");
            return IsPlain(folder) ? folder : Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), "Stem Player");
        }
    }

    // AMD's libraries can't load their graphics code from a path with letters such as those in Tiếng Việt.
    static bool IsPlain(string path) { return path.All(c => c < 128); }

    public static string Exe(string folder) { return Path.Combine(folder, "Stem Player.exe"); }

    public static void Log(string text) {
        lock (logLock) {
            try { File.AppendAllText(LogFile, DateTime.Now.ToString("HH:mm:ss ") + text.TrimEnd() + "\r\n"); }
            catch (IOException) { }
        }
    }

    // Runs a program without a console and returns what it printed.
    public static string Run(string exe, string arguments, IDictionary<string, string> environment) {
        Log("> " + Path.GetFileName(exe) + " " + arguments);
        var info = new ProcessStartInfo(exe, arguments) {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (environment != null)
            foreach (var pair in environment) info.EnvironmentVariables[pair.Key] = pair.Value;
        using (Process process = Process.Start(info)) {
            child = process;
            Task<string> errors = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            child = null;
            Log(output + errors.Result);
            if (process.ExitCode != 0)
                throw new Exception(Path.GetFileName(exe) + " stopped with code " + process.ExitCode
                    + ".\n" + LastLines(errors.Result));
            return output;
        }
    }

    static string LastLines(string text) {
        string[] lines = text.Trim().Split('\n');
        return string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 4)));
    }

    public static void StopChild() {
        try { if (child != null) child.Kill(); } catch (Exception) { }
    }

    // Downloads to a .part file, continues it after a dropped connection, and checks the hash.
    static void Download(string url, string path, string hash, Action<long> progress) {
        string part = path + ".part";
        long before = -1;
        for (int attempt = 1; ; attempt++) {
            long have = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (have > before) attempt = 1;  // only give up when it stops moving
            before = have;
            try {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.UserAgent = "StemPlayerSetup";
                request.ReadWriteTimeout = 60000;
                if (have > 0) request.AddRange(have);
                using (var response = (HttpWebResponse)request.GetResponse())
                using (Stream input = response.GetResponseStream())
                using (var file = new FileStream(part,
                    response.StatusCode == HttpStatusCode.PartialContent ? FileMode.Append : FileMode.Create)) {
                    var buffer = new byte[1 << 16];
                    int count;
                    while ((count = input.Read(buffer, 0, buffer.Length)) > 0) {
                        file.Write(buffer, 0, count);
                        progress(file.Length);
                    }
                }
                break;
            } catch (Exception error) {
                Log("Download attempt " + attempt + " of " + url + ": " + error.Message);
                var web = error as WebException;
                var reply = web == null ? null : web.Response as HttpWebResponse;
                if (reply != null && (int)reply.StatusCode == 416) break;  // already complete
                if (!(error is WebException || error is IOException)) throw;
                if (attempt == 4) throw new SetupError("The download stopped. Check your internet connection "
                    + "and free disk space, then try again. It continues where it left off.\n\n" + error.Message);
                Thread.Sleep(3000 * attempt);
            }
        }
        string actual;
        using (var sha = SHA256.Create())
        using (var file = File.OpenRead(part))
            actual = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        if (actual != hash) {
            File.Delete(part);
            throw new SetupError("A downloaded file was damaged or has changed. Try again.\n\n" + url);
        }
        if (File.Exists(path)) File.Delete(path);
        File.Move(part, path);
    }

    static long SizeOf(string folder) {
        long total = 0;
        try {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
                try { total += file.Length; } catch (IOException) { }
        } catch (Exception) { }  // files move around while uv works
        return total;
    }

    static byte[] Embedded(string name) {
        using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        using (var memory = new MemoryStream()) {
            stream.CopyTo(memory);
            return memory.ToArray();
        }
    }

    // Uses rd because .NET can't delete the folder links uv makes, or very long paths.
    static void DeleteFolder(string folder) {
        if (!Directory.Exists(folder)) return;
        Run(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c rd /s /q \"\\\\?\\" + Path.GetFullPath(folder) + "\"", null);
        if (Directory.Exists(folder)) throw new IOException("Couldn't delete " + folder);
    }

    public static bool IsRunning(string folder) {
        string start = Path.Combine(folder, "app") + "\\";
        foreach (Process process in Process.GetProcessesByName("pythonw"))
            try {
                if (process.MainModule.FileName.StartsWith(start, StringComparison.OrdinalIgnoreCase)) return true;
            } catch (Exception) { }
        return false;
    }

    public void Install(bool portable) {
        if (!IsPlain(Folder)) throw new SetupError("The folder name can only use English letters, because the "
            + "graphics libraries can't read others:\n" + Folder + "\n\nChoose another one, such as "
            + Path.GetPathRoot(Folder) + "Stem Player.");
        if (Directory.Exists(Folder) && Directory.EnumerateFileSystemEntries(Folder).Any()
            && !File.Exists(Exe(Folder)) && !Directory.Exists(work))
            throw new SetupError("This folder already has other files in it:\n" + Folder + "\n\nChoose another one.");
        if (IsRunning(Folder)) throw new SetupError("Stem Player is open. Close it, then try again.");

        string wanted = gpu.Torch + "\n" + Encoding.UTF8.GetString(Embedded("requirements.txt"));
        string marker = Path.Combine(app, "runtime.txt");
        string installed = File.Exists(marker) ? File.ReadAllText(marker) : "";
        bool haveRuntime = installed == wanted;
        // PyTorch is by far the biggest part, so an update keeps it unless it changed.
        bool haveTorch = installed.StartsWith(gpu.Torch + "\n") && File.Exists(Path.Combine(python, "python.exe"));
        string model = Path.Combine(app, "models", "BS-Rofo-SW-Fixed.ckpt");
        if (!haveTorch) {
            long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Folder))).AvailableFreeSpace;
            if (free < 9L << 30) throw new SetupError("Stem Player needs 9 GB of free space to install, and "
                + Path.GetPathRoot(Folder) + " has " + (free >> 30) + " GB. Free up some space or choose another drive.");
        }
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(Path.GetDirectoryName(model));

        // The model downloads alongside the libraries.
        Task modelTask = Task.Run(() => {
            if (!File.Exists(model)) Download(ModelUrl, model, ModelHash, n => Interlocked.Exchange(ref modelBytes, n));
            Interlocked.Exchange(ref modelBytes, ModelSize);
        });
        Task runtimeTask = Task.Run(() => { 
            if (haveRuntime) return;
            if (haveTorch) UpdateLibraries(marker, wanted);
            else InstallRuntime(marker, wanted);
        });
        long expected = haveTorch ? ModelSize : ModelSize + gpu.DownloadSize;
        string cache = Path.Combine(work, "cache");
        Task both = Task.WhenAll(modelTask, runtimeTask);
        while (!((IAsyncResult)both).AsyncWaitHandle.WaitOne(1500)) {
            if (modelTask.IsFaulted || runtimeTask.IsFaulted) { StopChild(); break; }
            long done = Interlocked.Read(ref modelBytes) + (haveTorch ? 0 : gpu.Amd ? SizeOf(cache) : Interlocked.Read(ref torchBytes));
            double part = Math.Min(0.99, done / (double)expected);
            report(part < 0.99
                ? string.Format("Downloading: {0:0.0} of about {1:0.0} GB", done / 1e9, expected / 1e9)
                : "Setting up the libraries. This can take a few minutes.", part);
        }
        Task failed = modelTask.IsFaulted ? modelTask : runtimeTask.IsFaulted ? runtimeTask : null;
        if (failed != null) throw failed.Exception.InnerException;

        report("Finishing", -1);
        foreach (string name in AppFiles) File.WriteAllBytes(Path.Combine(app, name), Embedded(name));
        File.WriteAllBytes(Exe(Folder), Embedded("Stem Player.exe"));
        try { DeleteFolder(work); } catch (Exception error) { Log("Leftover files: " + error.Message); }
        if (!portable) Register();
    }

    void UpdateLibraries(string marker, string wanted) {
        string list = Path.Combine(work, "requirements.txt");
        File.WriteAllBytes(list, Embedded("requirements.txt"));
        Run(Path.Combine(python, "python.exe"), "-E -s -m pip install --break-system-packages --no-input"
            + " --disable-pip-version-check --no-warn-script-location -r \"" + list + "\"", null);
        File.WriteAllText(marker, wanted);
    }

    void InstallRuntime(string marker, string wanted) {
        File.Delete(marker);
        string uv = Path.Combine(work, "uv.exe");
        if (!File.Exists(uv)) {
            string zip = Path.Combine(work, "uv.zip");
            Download(UvUrl, zip, UvHash, n => { });
            using (ZipArchive archive = ZipFile.OpenRead(zip)) archive.GetEntry("uv.exe").ExtractToFile(uv);
            File.Delete(zip);
        }
        var environment = new Dictionary<string, string> {
            { "UV_CACHE_DIR", Path.Combine(work, "cache") }, { "UV_NO_CONFIG", "1" }, { "UV_NO_PROGRESS", "1" },
            { "UV_HTTP_TIMEOUT", "300" }, { "UV_PYTHON_PREFERENCE", "only-managed" },
        };
        string installs = Path.Combine(work, "python");
        DeleteFolder(installs);
        DeleteFolder(python);
        Run(uv, "python install 3.12 --no-bin --no-registry --install-dir \"" + installs + "\"", environment);
        // The folder is named after the exact version. A shorter name next to it is a link to it.
        string real = new DirectoryInfo(installs).GetDirectories("cpython-3.12.*")
            .First(d => (d.Attributes & FileAttributes.ReparsePoint) == 0).FullName;
        Directory.Move(real, python);

        string list = Path.Combine(work, "requirements.txt");
        File.WriteAllBytes(list, Embedded("requirements.txt"));
        string torch = gpu.Torch, index = "";
        if (gpu.Amd) index = " --index-strategy unsafe-best-match --extra-index-url https://stable.repo.amd.com/rocm/whl-next/";
        else {
            torch = Path.Combine(work, gpu.Wheel);
            if (!File.Exists(torch)) Download(gpu.WheelUrl, torch, gpu.WheelHash, n => Interlocked.Exchange(ref torchBytes, n));
            Interlocked.Exchange(ref torchBytes, gpu.DownloadSize);
        }
        Run(uv, "pip install --python \"" + Path.Combine(python, "python.exe") + "\" --break-system-packages --compile-bytecode"
            + " --index-url https://pypi.org/simple" + index + " \"" + torch + "\" -r \"" + list + "\"", environment);
        File.WriteAllText(marker, wanted);
    }

    // Loads the libraries the way the app does and does some work on the card.
    public string Check() {
        report("Checking your graphics card", -1);
        try {
            return Run(Path.Combine(python, "python.exe"), "-E -s -c \"import webview, soundfile, imageio_ffmpeg, yt_dlp, ytmusicapi, deno, torch; "
                + "imageio_ffmpeg.get_ffmpeg_exe(); ok = torch.cuda.is_available(); "
                + "ok and torch.stft(torch.ones(1, 8192, device='cuda'), 2048, return_complex=True).abs().sum().item(); "
                + "print(torch.cuda.get_device_name(0) if ok else '')\"", null).Trim();
        } catch (Exception error) {
            throw new SetupError("Stem Player was installed, but a test on this computer failed. Install the latest "
                + "graphics driver, restart, and run this setup again.\n\n" + error.Message);
        }
    }

    static string[] Shortcuts {
        get {
            return new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.DesktopDirectory }
                .Select(f => Path.Combine(Environment.GetFolderPath(f), "Stem Player.lnk")).ToArray();
        }
    }

    void Register() {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        foreach (string path in Shortcuts) {
            dynamic link = shell.CreateShortcut(path);
            link.TargetPath = Exe(Folder);
            link.WorkingDirectory = Folder;
            link.Save();
        }
        string uninstaller = Path.Combine(Folder, "Uninstall.exe");
        string self = Assembly.GetExecutingAssembly().Location;
        if (!string.Equals(self, uninstaller, StringComparison.OrdinalIgnoreCase)) File.Copy(self, uninstaller, true);
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallKey)) {
            key.SetValue("DisplayName", "Stem Player");
            key.SetValue("DisplayIcon", Exe(Folder));
            key.SetValue("DisplayVersion", Assembly.GetExecutingAssembly().GetName().Version.ToString(2));
            key.SetValue("InstallLocation", Folder);
            key.SetValue("UninstallString", "\"" + uninstaller + "\" /uninstall");
            key.SetValue("EstimatedSize", (int)(InstalledSize / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

    // Removes only what setup made. Split songs stay in Music\Stem Player.
    public static void Uninstall(string folder) {
        if (!File.Exists(Exe(folder)) || !File.Exists(Path.Combine(folder, "app", "main.py")))
            throw new SetupError("Stem Player isn't in this folder:\n" + folder);
        if (IsRunning(folder)) throw new SetupError("Stem Player is open. Close it, then try again.");
        DeleteFolder(Path.Combine(folder, "app"));
        File.Delete(Exe(folder));
        for (int i = 0; ; i++)
            try { File.Delete(Path.Combine(folder, "Uninstall.exe")); break; }
            catch (UnauthorizedAccessException) { if (i == 10) throw; Thread.Sleep(500); }  // still closing
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);

        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(UninstallKey))
            if (key == null || !string.Equals(key.GetValue("InstallLocation") as string, folder,
                StringComparison.OrdinalIgnoreCase)) return;  // a portable copy: the rest isn't its own
        Registry.CurrentUser.DeleteSubKey(UninstallKey, false);
        foreach (string path in Shortcuts) File.Delete(path);
    }
}

class SetupWindow : Form {
    static readonly Color Back = Color.FromArgb(23, 33, 31), Ink = Color.FromArgb(236, 240, 232),
        Soft = Color.FromArgb(160, 174, 168), Accent = Color.FromArgb(240, 180, 90);
    readonly Label status = new Label(), place = new Label();
    readonly Button main = new Button(), change = new Button();
    readonly ProgressBar bar = new ProgressBar();
    readonly Gpu gpu;
    readonly bool portable;
    string folder;
    bool busy, done;

    public SetupWindow(Gpu gpu, string folder, bool portable) {
        this.gpu = gpu;
        this.folder = folder;
        this.portable = portable;
        Text = "Stem Player Setup";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(500, 290);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Back;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 10);

        var title = new Label { Text = "Stem Player", Font = new Font("Segoe UI Semibold", 20),
            Location = new Point(22, 18), AutoSize = true };
        var card = new Label { Text = "Graphics card: " + gpu.Name, Location = new Point(26, 66), Size = new Size(448, 22),
            AutoEllipsis = true };
        place.SetBounds(26, 92, 350, 22);
        place.ForeColor = Soft;
        place.AutoEllipsis = true;
        change.SetBounds(384, 87, 90, 30);
        change.Text = "Change...";
        status.SetBounds(26, 130, 448, 66);
        status.ForeColor = Soft;
        status.Text = "Setup downloads the libraries for your card and the splitting model. "
            + "It takes several GB and can take a while.";
        bar.SetBounds(26, 200, 448, 10);
        bar.Maximum = 1000;
        bar.Visible = false;
        main.SetBounds(334, 232, 140, 38);
        main.Text = "Install";
        foreach (Button button in new[] { main, change }) {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = Soft;
        }
        main.BackColor = Accent;
        main.ForeColor = Back;
        main.FlatAppearance.BorderSize = 0;
        AcceptButton = main;
        Controls.AddRange(new Control[] { title, card, place, change, status, bar, main });
        ShowFolder();

        change.Click += (s, e) => {
            using (var dialog = new FolderBrowserDialog { Description = "Stem Player gets its own folder inside the one you choose." })
                if (dialog.ShowDialog(this) == DialogResult.OK) {
                    this.folder = Path.Combine(dialog.SelectedPath, "Stem Player");
                    ShowFolder();
                }
        };
        main.Click += (s, e) => {
            if (!done) { Start(); return; }
            Process.Start(Setup.Exe(this.folder));
            Close();
        };
        FormClosing += (s, e) => {
            if (!busy) return;
            if (MessageBox.Show(this, "Stop installing? You can run setup again later. Finished downloads are kept.", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.No) { e.Cancel = true; return; }
            Setup.StopChild();
            Environment.Exit(1);
        };
    }

    void ShowFolder() { place.Text = "Folder: " + folder; }

    void Report(string text, double part) {
        if (IsDisposed) return;
        BeginInvoke((Action)(() => {
            status.Text = text;
            bar.Style = part < 0 ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
            if (part >= 0) bar.Value = (int)(part * 1000);
        }));
    }

    async void Start() {
        busy = true;
        main.Enabled = change.Enabled = false;
        main.Text = "Installing";
        bar.Visible = true;
        var setup = new Setup(folder, gpu, Report);
        string found = null, problem = null;
        Report("Starting", -1);
        await Task.Run(() => {
            try { setup.Install(portable); found = setup.Check(); }
            catch (Exception error) { problem = Program.Explain(error); }
        });
        busy = false;
        bar.Visible = false;
        main.Enabled = true;
        change.Enabled = problem != null;
        done = problem == null;
        main.Text = done ? "Open Stem Player" : "Try again";
        status.Text = !done ? "Setup didn't finish."
            : found != "" ? "Stem Player is ready."
            : "Stem Player is installed, but it can't use your graphics card yet. Install the latest "
                + (gpu.Amd ? "AMD" : "NVIDIA") + " driver and restart your computer.";
        if (!done) MessageBox.Show(this, problem, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}

static class Program {
    public static string Explain(Exception error) {
        Setup.Log(error.ToString());
        return error is SetupError ? error.Message
            : "Something went wrong. Try again; finished downloads are kept.\n\n" + error.Message
                + "\n\nDetails are in:\n" + Setup.LogFile;
    }

    static string Option(string[] args, string name) {
        string match = args.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));
        return match == null ? null : match.Substring(name.Length + 1);
    }

    static bool HasWebView() {
        const string id = @"Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        foreach (string path in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\" + id, @"HKEY_CURRENT_USER\Software\" + id }) {
            string version = Registry.GetValue(path, "pv", null) as string;
            if (!string.IsNullOrEmpty(version) && version != "0.0.0.0") return true;
        }
        return false;
    }

    [STAThread]
    static int Main(string[] args) {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        Application.EnableVisualStyles();
        bool silent = args.Contains("/silent"), portable = args.Contains("/portable");
        try {
            if (args.Contains("/uninstall")) return Uninstall(args, silent);
            File.Delete(Setup.LogFile);
            string folder = Path.GetFullPath(Option(args, "/dir") ?? InstalledFolder() ?? Setup.DefaultFolder);
            string build = Option(args, "/build");
            Gpu gpu = build != null ? new Gpu { Name = build, Build = build } : Gpu.Find();
            Setup.Log(gpu.Name + " -> " + gpu.Torch);
            if (!silent) {
                if (!HasWebView()) {
                    if (MessageBox.Show("Stem Player needs Microsoft's WebView2 Runtime, which is missing on this computer. "
                        + "Open Microsoft's download page?\n\nInstall the Evergreen version, then run this setup again.",
                        "Stem Player Setup", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) == DialogResult.OK)
                        Process.Start("https://developer.microsoft.com/microsoft-edge/webview2/");
                    return 1;
                }
                Application.Run(new SetupWindow(gpu, folder, portable));
                return 0;
            }
            string last = "";
            var setup = new Setup(folder, gpu, (text, part) => { if (text != last) Setup.Log(last = text); });
            setup.Install(portable);
            Setup.Log("PyTorch found: " + setup.Check());
            Setup.Log("Done");
            return 0;
        } catch (Exception error) {
            string message = Explain(error);
            if (!silent) MessageBox.Show(message, "Stem Player Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    static string InstalledFolder() {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(Setup.UninstallKey))
            return key == null ? null : key.GetValue("InstallLocation") as string;
    }

    static int Uninstall(string[] args, bool silent) {
        string folder = Option(args, "/dir");
        if (folder == null) {  // started from the folder it has to delete: continue from a copy
            string self = Application.ExecutablePath;
            if (!silent && MessageBox.Show("Remove Stem Player? The songs you split stay in your Music folder.",
                "Stem Player", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.No) return 1;
            string copy = Path.Combine(Path.GetTempPath(), "Stem Player Uninstall.exe");
            File.Copy(self, copy, true);
            Process.Start(copy, "/uninstall" + (silent ? " /silent" : "") + " \"/dir=" + Path.GetDirectoryName(self) + "\"");
            return 0;
        }
        Setup.Uninstall(folder);
        if (!silent) MessageBox.Show("Stem Player was removed.", "Stem Player", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
    }
}
