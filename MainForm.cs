using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace WebviewProcessBlocker
{
    public class MainForm : Form
    {
        private const string ScheduledTaskName = "WebviewProcessBlocker";
        private const string LegacyScheduledTaskName = "ProcessBlocker";
        private const int MaxMonitoredPrograms = 5;

        private static readonly Icon AppIcon = LoadAppIcon();

        private static Icon LoadAppIcon()
        {
            var asm = Assembly.GetExecutingAssembly();
            var resourceName = Array.Find(asm.GetManifestResourceNames(),
                n => n.EndsWith(".ico", StringComparison.OrdinalIgnoreCase));
            using var stream = asm.GetManifestResourceStream(resourceName);
            return new Icon(stream);
        }

        private readonly ProcessMonitor _monitor = new ProcessMonitor();
        private readonly string _configPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WebviewProcessBlocker", "config.txt");
        private static readonly string LegacyConfigPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ProcessBlocker", "config.txt");
        private readonly bool _autoStart;
        private bool _startHidden;
        private bool _suppressStartWithWindowsEvent;

        // Controles
        private CheckedListBox clbMonitoredPrograms;
        private TextBox txtNewMonitored;
        private Button btnAddMonitored;
        private Button btnBrowseMonitored;
        private Button btnRemoveMonitored;
        private Button btnStartStop;
        private TextBox txtLog;
        private NotifyIcon trayIcon;
        private ToolStripMenuItem trayToggleMonitoringItem;
        private CheckBox chkMinimizeToTray;
        private CheckBox chkStartWithWindows;

        public MainForm(bool autoStart = false)
        {
            _autoStart = autoStart;

            BuildUi();
            LoadConfig();

            _monitor.LogMessage += (s, msg) => AppendLog(msg);
            _monitor.ProcessBlocked += (s, args) =>
            {
                if (InvokeRequired)
                {
                    BeginInvoke(new Action(() => ShowBlockedBalloon(args)));
                    return;
                }
                ShowBlockedBalloon(args);
            };

            // Limpeza best-effort e assíncrona da Tarefa Agendada órfã que
            // instalações anteriores ao rename podem ter deixado para trás
            // (nome antigo "ProcessBlocker"). Não atrasa o startup.
            ThreadPool.QueueUserWorkItem(state => RunSchtasks($"/delete /tn \"{LegacyScheduledTaskName}\" /f", out _));

            UpdateStartWithWindowsCheckboxState();

            if (_autoStart && clbMonitoredPrograms.CheckedItems.Count > 0)
            {
                _startHidden = true;
                trayIcon.Visible = true;
                StartMonitoring();
            }
        }

        private void ShowBlockedBalloon(ProcessBlockedEventArgs args)
        {
            trayIcon.ShowBalloonTip(4000, "Process blocked",
                $"{args.ChildName} (started by {args.ParentName}) was terminated.",
                ToolTipIcon.Warning);
        }

        protected override void SetVisibleCore(bool value)
        {
            if (_startHidden && !IsHandleCreated)
            {
                CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        private void BuildUi()
        {
            Text = "Webview ProcessBlocker";
            Width = 640;
            Height = 470;
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = new Size(560, 400);
            MaximizeBox = false;
            Icon = AppIcon;

            var lblMonitored = new Label
            {
                Text = $"Programs to monitor (check to enable, max {MaxMonitoredPrograms}):",
                Left = 12, Top = 15, Width = 460
            };

            clbMonitoredPrograms = new CheckedListBox
            {
                Left = 12, Top = 38, Width = 460, Height = 110,
                CheckOnClick = true
            };

            btnRemoveMonitored = new Button
            {
                Text = "Remove selected", Left = 480, Top = 38, Width = 130, Height = 32
            };
            btnRemoveMonitored.Click += (s, e) =>
            {
                if (clbMonitoredPrograms.SelectedItem != null)
                    clbMonitoredPrograms.Items.RemoveAt(clbMonitoredPrograms.SelectedIndex);
            };

            txtNewMonitored = new TextBox { Left = 12, Top = 156, Width = 340 };
            btnAddMonitored = new Button { Text = "Add", Left = 358, Top = 154, Width = 110 };
            btnBrowseMonitored = new Button { Text = "Browse...", Left = 480, Top = 154, Width = 130 };

            btnBrowseMonitored.Click += (s, e) =>
            {
                using var ofd = new OpenFileDialog
                {
                    Filter = "Executables (*.exe)|*.exe|All files (*.*)|*.*",
                    Title = "Select the executable to monitor"
                };
                if (ofd.ShowDialog() == DialogResult.OK)
                {
                    txtNewMonitored.Text = Path.GetFileName(ofd.FileName);
                }
            };

            btnAddMonitored.Click += (s, e) => AddMonitoredProgram(txtNewMonitored.Text);

            btnStartStop = new Button
            {
                Text = "Start monitoring",
                Left = 12, Top = 194, Width = 200, Height = 32
            };
            btnStartStop.Click += BtnStartStop_Click;

            chkMinimizeToTray = new CheckBox
            {
                Text = "Minimize to tray on close",
                Left = 230, Top = 199, Width = 260,
                Checked = true
            };

            chkStartWithWindows = new CheckBox
            {
                Text = "Start with Windows (already monitoring)",
                Left = 230, Top = 222, Width = 300
            };
            chkStartWithWindows.CheckedChanged += ChkStartWithWindows_CheckedChanged;

            var lblLog = new Label { Text = "Log:", Left = 12, Top = 250, Width = 100 };

            txtLog = new TextBox
            {
                Left = 12, Top = 272, Width = 598, Height = 150,
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };

            Controls.Add(lblMonitored);
            Controls.Add(clbMonitoredPrograms);
            Controls.Add(btnRemoveMonitored);
            Controls.Add(txtNewMonitored);
            Controls.Add(btnAddMonitored);
            Controls.Add(btnBrowseMonitored);
            Controls.Add(btnStartStop);
            Controls.Add(chkMinimizeToTray);
            Controls.Add(chkStartWithWindows);
            Controls.Add(lblLog);
            Controls.Add(txtLog);

            // Ícone / menu da bandeja
            trayIcon = new NotifyIcon
            {
                Icon = AppIcon,
                Text = "Webview ProcessBlocker",
                Visible = false
            };
            var trayMenu = new ContextMenuStrip();
            trayToggleMonitoringItem = new ToolStripMenuItem("Start monitoring", null,
                (s, e) => { if (_monitor.IsRunning) StopMonitoring(); else StartMonitoring(); });
            trayMenu.Items.Add(trayToggleMonitoringItem);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("Open", null, (s, e) => RestoreFromTray());
            trayMenu.Items.Add("Exit", null, (s, e) => { trayIcon.Visible = false; Application.Exit(); });
            trayMenu.Opening += (s, e) =>
                trayToggleMonitoringItem.Text = _monitor.IsRunning ? "Stop monitoring" : "Start monitoring";
            trayIcon.ContextMenuStrip = trayMenu;
            trayIcon.DoubleClick += (s, e) => RestoreFromTray();

            Resize += (s, e) =>
            {
                if (WindowState == FormWindowState.Minimized && chkMinimizeToTray.Checked)
                {
                    Hide();
                    trayIcon.Visible = true;
                }
            };

            FormClosing += (s, e) =>
            {
                if (chkMinimizeToTray.Checked && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                    trayIcon.Visible = true;
                }
                else
                {
                    SaveConfig();
                    _monitor.Stop();
                }
            };
        }

        private void AddMonitoredProgram(string rawName)
        {
            var name = rawName.Trim();
            if (string.IsNullOrEmpty(name)) return;
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name += ".exe";

            for (int i = 0; i < clbMonitoredPrograms.Items.Count; i++)
            {
                if (string.Equals(clbMonitoredPrograms.Items[i].ToString(), name,
                    StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this, $"\"{name}\" is already in the list.",
                        "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }

            if (clbMonitoredPrograms.Items.Count >= MaxMonitoredPrograms)
            {
                MessageBox.Show(this,
                    $"You can monitor at most {MaxMonitoredPrograms} programs. Remove one before adding another.",
                    "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            clbMonitoredPrograms.Items.Add(name, true);
            txtNewMonitored.Clear();
        }

        private void RestoreFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            trayIcon.Visible = false;
        }

        private void BtnStartStop_Click(object sender, EventArgs e)
        {
            if (!_monitor.IsRunning)
                StartMonitoring();
            else
                StopMonitoring();
        }

        private bool StartMonitoring()
        {
            if (clbMonitoredPrograms.CheckedItems.Count == 0)
            {
                MessageBox.Show(this, "Check at least one program to monitor.",
                    "Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            _monitor.TargetProcessNames.Clear();
            foreach (var item in clbMonitoredPrograms.CheckedItems)
                _monitor.TargetProcessNames.Add(item.ToString());

            _monitor.Start();
            btnStartStop.Text = "Stop monitoring";
            SetConfigControlsEnabled(false);
            SaveConfig();
            return true;
        }

        private void StopMonitoring()
        {
            _monitor.Stop();
            btnStartStop.Text = "Start monitoring";
            SetConfigControlsEnabled(true);
        }

        private void SetConfigControlsEnabled(bool enabled)
        {
            clbMonitoredPrograms.Enabled = enabled;
            txtNewMonitored.Enabled = enabled;
            btnAddMonitored.Enabled = enabled;
            btnBrowseMonitored.Enabled = enabled;
            btnRemoveMonitored.Enabled = enabled;
        }

        private void ChkStartWithWindows_CheckedChanged(object sender, EventArgs e)
        {
            if (_suppressStartWithWindowsEvent) return;

            bool desired = chkStartWithWindows.Checked;
            bool ok = desired ? RegisterScheduledTask() : UnregisterScheduledTask();

            if (!ok)
            {
                _suppressStartWithWindowsEvent = true;
                chkStartWithWindows.Checked = !desired;
                _suppressStartWithWindowsEvent = false;
            }
        }

        private void UpdateStartWithWindowsCheckboxState()
        {
            _suppressStartWithWindowsEvent = true;
            chkStartWithWindows.Checked = QueryScheduledTaskExists();
            _suppressStartWithWindowsEvent = false;
        }

        private bool RegisterScheduledTask()
        {
            string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
            string arguments =
                $"/create /tn \"{ScheduledTaskName}\" /tr \"\\\"{exePath}\\\" --autostart\" /sc onlogon /rl highest /f";

            if (RunSchtasks(arguments, out string error))
            {
                AppendLog("Scheduled task created: the program will start with Windows already monitoring.");
                return true;
            }

            MessageBox.Show(this,
                $"Couldn't create the scheduled task for automatic startup.\n\n{error}",
                "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }

        private bool UnregisterScheduledTask()
        {
            string arguments = $"/delete /tn \"{ScheduledTaskName}\" /f";

            if (RunSchtasks(arguments, out string error))
            {
                AppendLog("Automatic startup scheduled task removed.");
                return true;
            }

            MessageBox.Show(this,
                $"Couldn't remove the automatic startup scheduled task.\n\n{error}",
                "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }

        private static bool QueryScheduledTaskExists()
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", $"/query /tn \"{ScheduledTaskName}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var proc = Process.Start(psi);
                proc.WaitForExit();
                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool RunSchtasks(string arguments, out string errorOutput)
        {
            errorOutput = string.Empty;
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var proc = Process.Start(psi);
                proc.WaitForExit();
                if (proc.ExitCode != 0)
                    errorOutput = proc.StandardError.ReadToEnd();
                return proc.ExitCode == 0;
            }
            catch (Exception ex)
            {
                errorOutput = ex.Message;
                return false;
            }
        }

        private void AppendLog(string message)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => AppendLog(message)));
                return;
            }
            txtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        }

        private void LoadConfig()
        {
            try
            {
                if (File.Exists(_configPath))
                {
                    LoadConfigFrom(_configPath);
                    return;
                }

                if (File.Exists(LegacyConfigPath))
                {
                    LoadLegacyConfig(LegacyConfigPath);
                    return;
                }

                // Instalação nova, sem config prévia: lista começa vazia.
                // "msedgewebview2.exe" não entra mais aqui - é sempre o
                // alvo do bloqueio, nunca um programa monitorado.
            }
            catch
            {
                // se der erro ao ler config, apenas ignora e segue vazio
            }
        }

        private void LoadConfigFrom(string path)
        {
            var lines = File.ReadAllLines(path);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (clbMonitoredPrograms.Items.Count >= MaxMonitoredPrograms) break;

                var parts = line.Split('|', 2);
                if (parts.Length != 2) continue;

                bool enabled = parts[0].Trim() == "1";
                string name = parts[1].Trim();
                if (string.IsNullOrEmpty(name)) continue;

                clbMonitoredPrograms.Items.Add(name, enabled);
            }
        }

        private void LoadLegacyConfig(string path)
        {
            var lines = File.ReadAllLines(path);
            if (lines.Length > 0 && !string.IsNullOrWhiteSpace(lines[0]))
            {
                // Formato antigo: linha 1 = alvo único. Vira a primeira
                // entrada da nova lista, já habilitada. O resto do arquivo
                // (lista de bloqueio antiga) não existe mais como conceito.
                clbMonitoredPrograms.Items.Add(lines[0].Trim(), true);
            }
        }

        private void SaveConfig()
        {
            try
            {
                var dir = Path.GetDirectoryName(_configPath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                using var writer = new StreamWriter(_configPath, false);
                for (int i = 0; i < clbMonitoredPrograms.Items.Count; i++)
                {
                    bool enabled = clbMonitoredPrograms.GetItemChecked(i);
                    writer.WriteLine($"{(enabled ? 1 : 0)}|{clbMonitoredPrograms.Items[i]}");
                }
            }
            catch
            {
                // não é crítico se a config não salvar
            }
        }
    }
}
