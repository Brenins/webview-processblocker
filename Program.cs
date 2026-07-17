using System;
using System.Windows.Forms;

namespace WebviewProcessBlocker
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool autoStart = Array.Exists(args,
                a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase));

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(autoStart));
        }
    }
}
