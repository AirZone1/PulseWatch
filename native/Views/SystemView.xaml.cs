using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PulseWatch.Core;

namespace PulseWatch.Views
{
    public partial class SystemView : UserControl, IView
    {
        private bool _loading;
        private bool _specsLoaded;
        private bool _monitorsLoaded;
        private bool _batteriesBusy;
        private string _conflictSig = "";
        private int _tick;

        public SystemView() { InitializeComponent(); }

        public async void OnShown()
        {
            _loading = true;
            lock (App.Config)
            {
                AutoClose.IsChecked = App.Config.CloseConflictsOnLaunch;
                StartMin.IsChecked = App.Config.StartMinimized;
                CloseToTray.IsChecked = App.Config.MinimizeToTray;
                PollCombo.SelectedItem = PollCombo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == App.Config.PollMs.ToString()) ?? PollCombo.Items[1];
                HddCombo.SelectedItem = HddCombo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == App.Config.HddPollSeconds.ToString()) ?? HddCombo.Items[1];
                HddSleep.IsChecked = App.Config.HddKeepAsleep;
                NvmeCombo.SelectedItem = NvmeCombo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == App.Config.NvmePollSeconds.ToString()) ?? NvmeCombo.Items[1];
                SafeCpu.Maximum = App.Hub.HwCpuLimitC;
                SafeGpu.Maximum = App.Hub.HwGpuLimitC;
                SafeCpu.Value = App.Config.SafetyCpuC;
                SafeGpu.Value = App.Config.SafetyGpuC;
                ExitFan.Value = App.Config.LianLiExitFanPct;
                RemoteEnable.IsChecked = App.Config.WebRemote.Enabled;
                RemoteControl.IsChecked = App.Config.WebRemote.AllowControl;
                RemotePort.Text = App.Config.WebRemote.Port.ToString();
                RemotePin.Text = App.Config.WebRemote.Pin;
            }
            LangHe.IsChecked = !L.En;
            LangEn.IsChecked = L.En;
            UpdateLabels();
            UpdateRemoteStatus();
            _loading = false;

            About.Text = L.T(
                "PulseWatch 2.1 · מרכז שליטה מאוחד לקירור, כרטיס מסך ותאורה.\n" +
                "מבוסס על: LibreHardwareMonitor + דרייבר PawnIO (חיישני לוח אם, CPU וסוללות), NVIDIA NVML ו-NvAPI (כוונון, עקומת מתח והגדרות דרייבר), " +
                "HidSharp ופרוטוקול ה-Galahad II מפרויקט הקוד הפתוח lian-li-linux.\n" + $"הגדרות: {AppPaths.DataDir}",
                "PulseWatch 2.1 · one control center for cooling, graphics card and lighting.\n" +
                "Built on LibreHardwareMonitor + the PawnIO driver (motherboard, CPU and battery sensors), NVIDIA NVML and NvAPI (tuning, V/F curve, driver settings), " +
                "HidSharp and the Galahad II protocol from the open-source lian-li-linux project.\n" + $"Settings: {AppPaths.DataDir}");

            bool startup = await Task.Run(StartupTask.IsEnabled);
            var plans = await Task.Run(PowerPlans.List);
            _loading = true;
            StartWithWindows.IsChecked = startup;
            PowerCombo.ItemsSource = plans;
            PowerCombo.SelectedItem = plans.FirstOrDefault(p => p.Active);
            _loading = false;

            _conflictSig = "";
            BuildConflicts();
            if (!_specsLoaded) { _specsLoaded = true; await LoadSpecs(); }
            BuildDrives();
            await BuildBatteriesAsync();
            if (!_monitorsLoaded) { _monitorsLoaded = true; await LoadMonitorsAsync(); }
        }

        public void Refresh()
        {
            if (++_tick % 3 == 0) BuildConflicts();
            if (_tick % 10 == 0) BuildDrives();
            if (_tick % 15 == 0) _ = BuildBatteriesAsync();
        }

        private void Lang_Checked(object sender, RoutedEventArgs e)
        {
            if (_loading || sender is not RadioButton rb) return;
            string code = (string)rb.Tag;
            if (code == L.Code) return;
            MainWindow.Instance?.ShowToast(code == "en" ? "Switching to English — PulseWatch restarts…" : "עובר לעברית — PulseWatch מופעל מחדש…");
            Dispatcher.BeginInvoke(new Action(() => App.RestartWithLanguage(code)), System.Windows.Threading.DispatcherPriority.Background);
        }

        // ───────────── specs ─────────────

        private static string Wmi(string cls, string prop, string? where = null)
        {
            try
            {
                using var s = new ManagementObjectSearcher($"SELECT {prop} FROM {cls}" + (where != null ? " WHERE " + where : ""));
                foreach (var o in s.Get()) return o[prop]?.ToString()?.Trim() ?? "";
            }
            catch { }
            return "";
        }

        private async Task LoadSpecs()
        {
            var rows = await Task.Run(() =>
            {
                var list = new List<(string k, string v)>();
                string cpu = Wmi("Win32_Processor", "Name");
                string cores = Wmi("Win32_Processor", "NumberOfCores");
                list.Add((L.T("מעבד", "Processor"), $"{cpu}\n" + L.T($"{cores} ליבות · {Environment.ProcessorCount} תהליכונים", $"{cores} cores · {Environment.ProcessorCount} threads")));
                list.Add((L.T("לוח אם", "Motherboard"), $"{Wmi("Win32_BaseBoard", "Manufacturer")} {Wmi("Win32_BaseBoard", "Product")}\nBIOS {Wmi("Win32_BIOS", "SMBIOSBIOSVersion")}"));
                try
                {
                    using var s = new ManagementObjectSearcher("SELECT Capacity, ConfiguredClockSpeed, Manufacturer, PartNumber FROM Win32_PhysicalMemory");
                    var sticks = s.Get().Cast<ManagementObject>().ToList();
                    double gb = sticks.Sum(m => Convert.ToDouble(m["Capacity"] ?? 0)) / 1073741824.0;
                    var first = sticks.FirstOrDefault();
                    list.Add((L.T("זיכרון", "Memory"), $"{gb:0} GB · {sticks.Count} {L.T("מקלות", "sticks")} · {first?["ConfiguredClockSpeed"]} MT/s\n{first?["Manufacturer"]?.ToString()?.Trim()} {first?["PartNumber"]?.ToString()?.Trim()}"));
                }
                catch { }
                var gpu = App.Hub.Gpu;
                if (gpu != null) list.Add((L.T("כרטיס מסך", "Graphics card"), $"{gpu.Name}\n{L.T("דרייבר", "Driver")} {gpu.Driver} · {(App.Hub.GpuLive?.VramTotalMb ?? 0) / 1024:0} GB VRAM"));
                if (App.Hub.Aio != null) list.Add((L.T("קירור נוזלי", "Liquid cooler"), $"Lian Li {App.Hub.Aio.Model}\n{L.T("קושחה", "Firmware")} {App.Hub.Aio.Firmware}"));
                if (App.Hub.SuperIoChip != null) list.Add((L.T("בקר מאווררים", "Fan controller"), $"{App.Hub.SuperIoChip} · {App.Hub.Channels.Count(c => c.Kind is ChannelKind.Motherboard or ChannelKind.NvmeFan)} {L.T("ערוצי PWM", "PWM channels")}"));
                list.Add((L.T("מערכת הפעלה", "Operating system"), $"{Wmi("Win32_OperatingSystem", "Caption")}\nBuild {Environment.OSVersion.Version.Build}"));
                return list;
            });
            Specs.Children.Clear();
            foreach (var (k, v) in rows) Specs.Children.Add(Row(k, v));
        }

        private FrameworkElement Row(string key, string value)
        {
            var g = new Grid { Margin = new Thickness(0, 8, 0, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.Children.Add(new TextBlock { Text = key, Style = (Style)FindResource("Caption") });
            var v = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 19 };
            Grid.SetColumn(v, 1);
            g.Children.Add(v);
            return g;
        }

        private void BuildDrives()
        {
            Drives.Children.Clear();
            var all = App.Hub.AllSensors.Where(s => s.HardwareKind == "Storage" && !s.Id.StartsWith("virt/")).ToList();
            foreach (var hw in all.GroupBy(s => s.Hardware))
            {
                SensorInfo? Get(Func<SensorInfo, bool> f) => hw.FirstOrDefault(f);
                var temp = Get(s => s.Type == "Temperature" && (s.Name.Contains("Composite") || s.Name == "Temperature"));
                var life = Get(s => s.Type == "Level" && s.Name == "Life");
                var hours = Get(s => s.Name == "Power On Hours");
                var written = Get(s => s.Type == "Data" && s.Name == "Data Written");
                var total = Get(s => s.Name == "Total Space");
                var used = Get(s => s.Name == "Used Space");

                var parts = new List<string>();
                bool asleep = App.Hub.SleepingDrives.Keys.Any(k => hw.Any(s => s.Id.StartsWith(k + "/")));
                if (asleep) parts.Add(L.T("💤 במצב שינה — מוצג הערך האחרון", "💤 asleep — showing the last reading"));
                if (total?.HasValue == true) parts.Add($"{total.Value / 1000:0.#} TB");
                if (used?.HasValue == true) parts.Add(L.T($"{used.Value:0}% בשימוש", $"{used.Value:0}% used"));
                if (hours?.HasValue == true) parts.Add(L.T($"{hours.Value:0} שעות פעולה", $"{hours.Value:0} power-on hours"));
                if (written?.HasValue == true) parts.Add(L.T($"{written.Value / 1000:0.0} TB נכתבו", $"{written.Value / 1000:0.0} TB written"));

                var card = new Border { Style = (Style)FindResource("SubCard"), Margin = new Thickness(0, 8, 0, 0) };
                var dp = new DockPanel();
                var right = new StackPanel { Orientation = Orientation.Horizontal };
                DockPanel.SetDock(right, Dock.Right);
                if (life?.HasValue == true)
                    right.Children.Add(new TextBlock { Text = L.T($"בריאות {life.Value:0}%", $"Health {life.Value:0}%"), Foreground = Ui.Res(life.Value >= 80 ? "Good" : life.Value >= 50 ? "Warn" : "Hot"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center });
                right.Children.Add(new TextBlock { Text = temp?.HasValue == true ? $"{temp.Value:0}°C" : "—", Style = (Style)FindResource("Num"), Foreground = MainWindow.TempBrush(temp?.Value ?? float.NaN, 55, 65), VerticalAlignment = VerticalAlignment.Center });
                dp.Children.Add(right);
                var left = new StackPanel();
                left.Children.Add(new TextBlock { Text = hw.Key.Trim(), FontWeight = FontWeights.SemiBold, FlowDirection = FlowDirection.LeftToRight, HorizontalAlignment = HorizontalAlignment.Left });
                left.Children.Add(new TextBlock { Text = string.Join("  ·  ", parts), Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap });
                dp.Children.Add(left);
                card.Child = dp;
                Drives.Children.Add(card);
            }
        }

        // ───────────── conflicts ─────────────

        private void BuildConflicts()
        {
            string sig = string.Join(",", Conflicts.Apps.Select(a => a.Key + a.Running));
            if (sig == _conflictSig) return;
            _conflictSig = sig;
            ConflictsHost.Children.Clear();
            // only what is on this PC: no "hand back control" for an app that was never installed
            foreach (var app in Conflicts.Apps.Where(a => a.IsPresent()))
            {
                var card = new Border { Style = (Style)FindResource("SubCard"), Margin = new Thickness(0, 8, 0, 0) };
                var dp = new DockPanel();
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(buttons, Dock.Right);
                CheckBox? optional = null;
                if (app.OptionalServices.Length > 0 && app.Running)
                {
                    optional = new CheckBox { Content = L.T($"כולל {app.OptionalLabel}", $"incl. {app.OptionalLabel}"), FontSize = 11.5, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
                        ToolTip = L.T($"עוצר גם את השירות {app.OptionalLabel} של היצרן", $"Also stops the vendor's {app.OptionalLabel} service") };
                    buttons.Children.Add(optional);
                }
                if (app.Running)
                {
                    var close = new Button { Content = L.T("סגור והשתלט", "Close and take over"), Style = (Style)FindResource("Primary"), Padding = new Thickness(12, 5, 12, 5) };
                    close.Click += async (_, _) =>
                    {
                        close.IsEnabled = false;
                        bool opt = optional?.IsChecked == true;
                        string msg = await Task.Run(() => Conflicts.Close(app, opt));
                        Conflicts.Refresh(App.Config);
                        MainWindow.Instance?.ShowToast(msg);
                        _conflictSig = "";
                        BuildConflicts();
                    };
                    buttons.Children.Add(close);
                }
                else
                {
                    var restore = new Button { Content = L.T("החזר שליטה", "Hand back control"), Padding = new Thickness(12, 5, 12, 5),
                        ToolTip = L.T("מפעיל מחדש את התוכנה ואת השירותים שלה. PulseWatch יעבור לקריאה בלבד עבור החומרה הזו.", "Restarts the app and its services. PulseWatch switches to read-only for that hardware.") };
                    restore.Click += async (_, _) =>
                    {
                        restore.IsEnabled = false;
                        string msg = await Task.Run(() => Conflicts.Restore(app));
                        MainWindow.Instance?.ShowToast(msg);
                        await Task.Delay(2500);
                        Conflicts.Refresh(App.Config);
                        _conflictSig = "";
                        BuildConflicts();
                    };
                    buttons.Children.Add(restore);
                }
                dp.Children.Add(buttons);
                var left = new StackPanel();
                var title = new StackPanel { Orientation = Orientation.Horizontal };
                title.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = Ui.Res(app.Running ? "Warn" : "Good"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
                title.Children.Add(new TextBlock { Text = app.Title, FontWeight = FontWeights.SemiBold });
                left.Children.Add(title);
                left.Children.Add(new TextBlock
                {
                    Text = app.Running ? L.T($"פועל ושולט ב{app.Affects}", $"Running — controls {app.Affects}") : L.T($"סגור — PulseWatch שולט ב{app.Affects}", $"Closed — PulseWatch controls {app.Affects}"),
                    Style = (Style)FindResource("Caption"), Margin = new Thickness(16, 3, 0, 0), TextWrapping = TextWrapping.Wrap
                });
                dp.Children.Add(left);
                card.Child = dp;
                ConflictsHost.Children.Add(card);
            }
        }

        // ───────────── settings ─────────────

        private void UpdateLabels()
        {
            if (SafeCpuVal == null || SafeGpuVal == null || ExitFanVal == null) return;
            SafeCpuVal.Text = SafeCpu.Value >= SafeCpu.Maximum - 0.1 ? L.T($"{SafeCpu.Value:0}°C · גבול החומרה", $"{SafeCpu.Value:0} °C · hardware limit") : $"{SafeCpu.Value:0}°C";
            SafeGpuVal.Text = SafeGpu.Value >= SafeGpu.Maximum - 0.1 ? L.T($"{SafeGpu.Value:0}°C · גבול החומרה", $"{SafeGpu.Value:0} °C · hardware limit") : $"{SafeGpu.Value:0}°C";
            ExitFanVal.Text = $"{ExitFan.Value:0}%";
        }

        private void Setting_Changed(object sender, EventArgs e)
        {
            UpdateLabels();
            if (_loading || !IsLoaded) return;
            lock (App.Config)
            {
                App.Config.CloseConflictsOnLaunch = AutoClose.IsChecked == true;
                App.Config.StartMinimized = StartMin.IsChecked == true;
                App.Config.MinimizeToTray = CloseToTray.IsChecked == true;
                if (PollCombo.SelectedItem is ComboBoxItem it && int.TryParse((string)it.Tag, out int ms)) App.Config.PollMs = ms;
                if (HddCombo.SelectedItem is ComboBoxItem hi && int.TryParse((string)hi.Tag, out int hs)) App.Config.HddPollSeconds = hs;
                App.Config.HddKeepAsleep = HddSleep.IsChecked == true;
                if (NvmeCombo.SelectedItem is ComboBoxItem ni && int.TryParse((string)ni.Tag, out int ns)) App.Config.NvmePollSeconds = ns;
                App.Config.SafetyCpuC = SafeCpu.Value;
                App.Config.SafetyGpuC = SafeGpu.Value;
                App.Config.LianLiExitFanPct = ExitFan.Value;
            }
            App.SaveSoon();
        }

        private async void Startup_Changed(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            bool on = StartWithWindows.IsChecked == true;
            string? err = await Task.Run(() => on ? StartupTask.Enable() : StartupTask.Disable());
            if (err != null) MainWindow.Instance?.ShowToast(L.T("לא ניתן לעדכן הפעלה אוטומטית: ", "Could not update auto-start: ") + err, MainWindow.ToastKind.Error);
            else MainWindow.Instance?.ShowToast(on ? L.T("PulseWatch יופעל אוטומטית בכניסה ל-Windows (ממוזער למגש)", "PulseWatch will start with Windows (minimized to the tray)") : L.T("ההפעלה האוטומטית בוטלה", "Auto-start disabled"));
        }

        private async void Power_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_loading || PowerCombo.SelectedItem is not PowerPlan p) return;
            bool ok = await Task.Run(() => PowerPlans.SetActive(p.Guid));
            MainWindow.Instance?.ShowToast(ok ? L.T($"תוכנית חשמל: {p.Name}", $"Power plan: {p.Name}") : L.T("לא ניתן להחליף תוכנית חשמל", "Could not change the power plan"), ok ? MainWindow.ToastKind.Info : MainWindow.ToastKind.Error);
        }

        private void OpenData_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.DataDir}\"") { UseShellExecute = true });
        private void OpenLog_Click(object sender, RoutedEventArgs e) { try { Process.Start(new ProcessStartInfo(AppPaths.LogFile) { UseShellExecute = true }); } catch { } }
        private void Exit_Click(object sender, RoutedEventArgs e) => MainWindow.Instance?.ExitApp();

        // ───────────── export / import settings ─────────────

        private void ExportCfg_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                FileName = $"pulsewatch-config-{DateTime.Now:yyyyMMdd}.json",
                Filter = "JSON|*.json"
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                lock (App.Config) ConfigStore.Save(App.Config);
                System.IO.File.Copy(AppPaths.ConfigFile, dlg.FileName, overwrite: true);
                MainWindow.Instance?.ShowToast(L.T("ההגדרות נשמרו: ", "Settings exported: ") + dlg.FileName);
            }
            catch (Exception ex)
            {
                MainWindow.Instance?.ShowToast(L.T("ייצוא נכשל: ", "Export failed: ") + ex.Message, MainWindow.ToastKind.Error);
            }
        }

        private void ImportCfg_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "JSON|*.json" };
            if (dlg.ShowDialog() != true) return;
            try
            {
                var imported = ConfigStore.LoadFile(dlg.FileName);
                ConfigStore.ApplyImported(App.Config, imported);
                App.Hub.EnsureImportedChannels();
                lock (App.Config) ConfigStore.Save(App.Config);
                App.SyncRemote();
                MainWindow.Instance?.SyncProfileBar();
                MainWindow.Instance?.Automation?.ApplySettings();
                OnShown();
                MainWindow.Instance?.ShowToast(L.T("ההגדרות יובאו והוחלו בהצלחה", "Settings imported and applied"));
            }
            catch (Exception ex)
            {
                MainWindow.Instance?.ShowToast(L.T("קובץ ההגדרות אינו תקין: ", "Invalid settings file: ") + ex.Message, MainWindow.ToastKind.Error);
            }
        }

        // ───────────── batteries, UPS & wireless peripherals ─────────────

        private async Task BuildBatteriesAsync()
        {
            if (_batteriesBusy) return;
            _batteriesBusy = true;
            try
            {
                var peripherals = await Task.Run(Peripherals.ReadAll);
                var batSensors = App.Hub.AllSensors.Where(s => s.HardwareKind == "Battery").ToList();
                BatteriesHost.Children.Clear();

                foreach (var hw in batSensors.GroupBy(s => s.Hardware))
                {
                    var level = hw.FirstOrDefault(s => s.Type == "Level" && s.Name.Contains("Charge", StringComparison.OrdinalIgnoreCase))
                             ?? hw.FirstOrDefault(s => s.Type == "Level");
                    var deg = hw.FirstOrDefault(s => s.Type == "Level" && s.Name.Contains("Degradation", StringComparison.OrdinalIgnoreCase));
                    var power = hw.FirstOrDefault(s => s.Type == "Power");
                    var volt = hw.FirstOrDefault(s => s.Type == "Voltage");

                    var meta = new List<string>();
                    if (power?.HasValue == true) meta.Add($"{power.Value:0.0} W");
                    if (volt?.HasValue == true) meta.Add($"{volt.Value:0.00} V");
                    if (deg?.HasValue == true) meta.Add(L.T($"בלאי {deg.Value:0}%", $"Wear {deg.Value:0}%"));

                    double pct = level?.HasValue == true ? level.Value : double.NaN;
                    BatteriesHost.Children.Add(BatteryRow(hw.Key.Trim(), string.Join("  ·  ", meta), pct, true));
                }

                foreach (var p in peripherals)
                {
                    string sub = p.Connected ? L.T("מחובר", "Connected") : L.T("לא מחובר · קריאה אחרונה", "Offline · last reading");
                    BatteriesHost.Children.Add(BatteryRow(p.Name, sub, p.Percent, p.Connected));
                }

                BatteriesCard.Visibility = BatteriesHost.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            finally { _batteriesBusy = false; }
        }

        private FrameworkElement BatteryRow(string title, string subtitle, double pct, bool active)
        {
            var card = new Border { Style = (Style)FindResource("SubCard"), Margin = new Thickness(0, 8, 0, 0), Opacity = active ? 1.0 : 0.65 };
            var dp = new DockPanel();
            var val = new TextBlock
            {
                Text = double.IsNaN(pct) ? "—" : $"{pct:0}%",
                Style = (Style)FindResource("Num"),
                Foreground = double.IsNaN(pct) ? Ui.Res("Muted") : Ui.Res(pct <= 15 ? "Hot" : pct <= 30 ? "Warn" : "Good"),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(val, Dock.Right);
            dp.Children.Add(val);
            var left = new StackPanel();
            left.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FlowDirection = FlowDirection.LeftToRight, HorizontalAlignment = HorizontalAlignment.Left });
            if (!string.IsNullOrEmpty(subtitle))
                left.Children.Add(new TextBlock { Text = subtitle, Style = (Style)FindResource("Caption"), Margin = new Thickness(0, 3, 0, 0) });
            dp.Children.Add(left);
            card.Child = dp;
            return card;
        }

        // ───────────── monitor brightness (DDC/CI + built-in panel) ─────────────

        private async Task LoadMonitorsAsync()
        {
            var monitors = await Task.Run(DisplayBrightness.List);
            MonitorsHost.Children.Clear();
            if (monitors.Count == 0)
            {
                MonitorsCard.Visibility = Visibility.Collapsed;
                return;
            }
            MonitorsCard.Visibility = Visibility.Visible;
            foreach (var m in monitors)
            {
                var sp = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
                var head = new DockPanel();
                var val = new TextBlock { Text = $"{m.Current}%", Style = (Style)FindResource("Num"), FontSize = 14 };
                DockPanel.SetDock(val, Dock.Right);
                head.Children.Add(val);
                head.Children.Add(new TextBlock { Text = m.Name, FontSize = 12.5, FlowDirection = FlowDirection.LeftToRight, HorizontalAlignment = HorizontalAlignment.Left, TextTrimming = TextTrimming.CharacterEllipsis });
                sp.Children.Add(head);

                var slider = new Slider { Minimum = m.Min, Maximum = m.Max, Value = m.Current, TickFrequency = 1, IsSnapToTickEnabled = true, Margin = new Thickness(0, 4, 0, 0) };
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
                string mKey = m.Key;
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    int v = (int)slider.Value;
                    Task.Run(() => DisplayBrightness.Set(mKey, v));
                    lock (App.Config) App.Config.Brightness[mKey] = v;
                    App.SaveSoon();
                };
                slider.ValueChanged += (_, _) => { val.Text = $"{slider.Value:0}%"; timer.Stop(); timer.Start(); };
                sp.Children.Add(slider);
                MonitorsHost.Children.Add(sp);
            }
        }

        // ───────────── mobile LAN dashboard & remote ─────────────

        private void Remote_Changed(object sender, EventArgs e)
        {
            if (_loading || !IsLoaded) return;
            lock (App.Config)
            {
                App.Config.WebRemote.Enabled = RemoteEnable.IsChecked == true;
                App.Config.WebRemote.AllowControl = RemoteControl.IsChecked == true;
                if (int.TryParse(RemotePort.Text.Trim(), out int port) && port is >= 1024 and <= 65535)
                    App.Config.WebRemote.Port = port;
                else
                    RemotePort.Text = App.Config.WebRemote.Port.ToString();
                App.Config.WebRemote.Pin = RemotePin.Text.Trim();
            }
            App.SaveSoon();
            App.SyncRemote();
            UpdateRemoteStatus();
        }

        private string PrimaryRemoteUrl()
        {
            int port;
            lock (App.Config) port = App.Config.WebRemote.Port;
            return WebRemote.LocalUrls(port).First();
        }

        private void UpdateRemoteStatus()
        {
            bool enabled;
            int port;
            lock (App.Config) { enabled = App.Config.WebRemote.Enabled; port = App.Config.WebRemote.Port; }
            if (!enabled)
            {
                RemoteStatus.Text = L.T("כבוי. כשמופעל, אפשר לפתוח מהטלפון דרך ה-Wi-Fi הביתי.", "Disabled. When enabled, open from your phone over home Wi-Fi.");
                RemoteLinks.Visibility = Visibility.Collapsed;
                return;
            }
            if (App.Remote.LastError != null)
            {
                RemoteStatus.Text = L.T("שגיאה בפתיחת הפורט: ", "Could not open port: ") + App.Remote.LastError;
                RemoteLinks.Visibility = Visibility.Collapsed;
                return;
            }
            var urls = WebRemote.LocalUrls(port);
            RemoteStatus.Text = L.T("פעיל בכתובת: ", "Active at: ") + string.Join("  ·  ", urls)
                              + L.T("\nאם הטלפון לא מתחבר, אשר את PulseWatch בחומת האש של Windows (רשת פרטית).", "\nIf your phone cannot connect, allow PulseWatch in Windows Firewall (Private network).");
            RemoteLinks.Visibility = Visibility.Visible;
        }

        private void CopyRemote_Click(object sender, RoutedEventArgs e)
        {
            string url = PrimaryRemoteUrl();
            try
            {
                Clipboard.SetText(url);
                MainWindow.Instance?.ShowToast(L.T("הועתק ללוח: ", "Copied: ") + url);
            }
            catch { }
        }

        private void OpenRemote_Click(object sender, RoutedEventArgs e)
        {
            try { Process.Start(new ProcessStartInfo(PrimaryRemoteUrl()) { UseShellExecute = true }); } catch { }
        }
    }
}
