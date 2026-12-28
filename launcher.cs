// The small exe you double-click. It starts the bundled Python without a console.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

[assembly: AssemblyTitle("Stem Player")]
[assembly: AssemblyProduct("Stem Player")]
[assembly: AssemblyVersion("1.0.0.0")]

static class Launcher {
    [STAThread]
    static void Main() {
        string app = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app");
        try {
            Process.Start(new ProcessStartInfo {
                FileName = Path.Combine(app, "python", "pythonw.exe"),
                Arguments = "-E -s \"" + Path.Combine(app, "main.py") + "\"",
                WorkingDirectory = app,
                UseShellExecute = false
            });
        } catch (Exception error) {
            MessageBox.Show("Stem Player couldn't start. Keep the \"app\" folder next to Stem Player.exe.\n\n" + error.Message,
                "Stem Player", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
