using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AgentUsageTaskbar
{
    internal sealed class TaskbarApp : ApplicationContext
    {
        private const int OfflineAfterFailures = 5;
        private const int MaxVisibleProviders = 2;
        // Listed in the picker even before the service reports them.
        private static readonly string[][] KnownProviders = { new[] { "claude", "Claude" }, new[] { "codex", "Codex" }, new[] { "agy", "AGY" } };

        private readonly Options _options;
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1500) };
        // A manual refresh waits for the plan usage endpoints, which can take several seconds.
        private readonly HttpClient _refreshHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private readonly Timer _spinnerTimer = new Timer { Interval = 120 };
        private readonly Timer _refreshTimer = new Timer { Interval = 1000 };
        private readonly Timer _layoutTimer = new Timer { Interval = 2000 };
        private readonly Timer _hoverTimer = new Timer { Interval = 350 };
        // While the card is open, checks where the pointer is. Mouse-leave messages alone are not
        // reliable once the card resizes under the pointer (fold, menu slide).
        private readonly Timer _hideTimer = new Timer { Interval = 100 };
        // Grace period so the pointer can cross the gap between the band and the card.
        private static readonly TimeSpan HideAfter = TimeSpan.FromMilliseconds(300);
        private DateTime? _awaySince;
        private readonly BandRenderer _renderer = new BandRenderer();
        private readonly DetailsPopup _popup = new DetailsPopup();

        private BandWindow _band;
        private UsageSnapshot _snapshot;
        private int _failures = OfflineAfterFailures;
        private bool _refreshing;
        private bool _manualRefreshing;
        private int _spinnerFrame;
        private bool _hovering;
        private bool _lightTheme;
        private Rectangle _bandScreenBounds;
        private Size _lastBitmapSize;

        public TaskbarApp(Options options)
        {
            _options = options;
            _popup.ActionClicked += (s, id) => Guard(() => HandleAction(id));

            _refreshTimer.Tick += async (s, e) => await RefreshAsync();
            _layoutTimer.Tick += (s, e) => Guard(EnsureBand);
            _hoverTimer.Tick += (s, e) => Guard(ShowPopup);
            _hideTimer.Tick += (s, e) => Guard(HidePopupIfAway);
            _spinnerTimer.Tick += (s, e) => { _spinnerFrame++; Guard(Redraw); };
            Guard(EnsureBand);
            _refreshTimer.Start();
            _layoutTimer.Start();
            _ = RefreshAsync();
        }

        #region Data

        private async Task RefreshAsync()
        {
            if (_refreshing) return;
            _refreshing = true;
            try
            {
                var json = await _http.GetStringAsync(_options.BaseUrl + "/api/taskbar");
                _snapshot = UsageSnapshot.Parse(json);
                _failures = 0;
            }
            catch (Exception error) when (error is HttpRequestException || error is TaskCanceledException || error is ArgumentException || error is InvalidOperationException)
            {
                // The service may be restarting; keep the last values briefly before showing offline.
                _failures++;
            }
            catch (Exception error)
            {
                _failures++;
                Log(error);
            }
            finally
            {
                _refreshing = false;
            }
            Guard(Redraw);
        }

        private bool Offline => _failures >= OfflineAfterFailures;

        // Refresh button on the card: rescan logs and re-query plan usage now, showing a spinner until the service answers.
        private async Task ManualRefreshAsync()
        {
            if (_manualRefreshing) return;
            _manualRefreshing = true;
            _spinnerFrame = 0;
            _spinnerTimer.Start();
            Guard(Redraw);
            try
            {
                using (var response = await _refreshHttp.PostAsync(_options.BaseUrl + "/api/refresh", new StringContent("")))
                {
                    response.EnsureSuccessStatusCode();
                    _snapshot = UsageSnapshot.Parse(await response.Content.ReadAsStringAsync());
                    _failures = 0;
                }
            }
            catch (Exception error) when (error is HttpRequestException || error is TaskCanceledException)
            {
                // Service down or slow: the regular poll keeps showing the last values or "offline".
            }
            catch (Exception error)
            {
                Log(error);
            }
            finally
            {
                _manualRefreshing = false;
                _spinnerTimer.Stop();
            }
            Guard(Redraw);
        }

        #endregion

        #region Taskbar hosting

        private void EnsureBand()
        {
            var taskbar = Native.FindWindow("Shell_TrayWnd", null);
            if (taskbar == IntPtr.Zero)
            {
                // Explorer is restarting; the old band died with the old taskbar.
                DisposeBand();
                return;
            }
            if (_band == null || _band.Host != taskbar || !_band.IsAlive)
            {
                DisposeBand();
                _band = new BandWindow(taskbar);
                _band.MouseEntered += (s, e) =>
                {
                    _hovering = true;
                    if (!_popup.Visible) _hoverTimer.Start();
                };
                _band.MouseLeft += (s, e) => { _hovering = false; _hoverTimer.Stop(); };
                // Right click opens the card on its menu page; refresh is a button on the card.
                _band.RightClicked += (s, e) => Guard(ShowMenu);
                _lastBitmapSize = Size.Empty;
            }
            _lightTheme = ReadLightTheme();
            Redraw();
        }

        private void Redraw()
        {
            if (_band == null || !_band.IsAlive) return;
            var taskbar = _band.Host;
            if (!Native.GetClientRect(taskbar, out var client) || !Native.GetWindowRect(taskbar, out var window)) return;
            var scale = Native.GetDpiForWindow(taskbar) / 96f;
            if (scale <= 0) scale = 1;
            var visible = BandLayout.VisibleBounds(Native.ToRectangle(window), Screen.FromHandle(taskbar).WorkingArea);

            using (var bitmap = _renderer.Render(_snapshot, Offline, _lightTheme, scale, visible.Height, _manualRefreshing ? _spinnerFrame : (int?)null, VisibleProviderIds()))
            {
                var x = ComputeLeft(taskbar, client, window, bitmap.Width, scale);
                var bounds = new Rectangle(x, visible.Top, bitmap.Width, visible.Height);
                _band.Place(bounds);
                _band.Present(bitmap);
                _lastBitmapSize = bitmap.Size;
                _bandScreenBounds = new Rectangle(window.Left + x, window.Top + visible.Top, bitmap.Width, visible.Height);
            }
            if (_popup.Visible) ShowPopup();
        }

        private int ComputeLeft(IntPtr taskbar, Native.RECT client, Native.RECT window, int width, float scale)
        {
            if (_options.Settings.OffsetX.HasValue) return (int)(_options.Settings.OffsetX.Value * scale);
            var advanced = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            using (advanced)
            {
                var centered = advanced == null || !(advanced.GetValue("TaskbarAl") is int alignment) || alignment != 0;
                if (centered)
                {
                    // Centered icons leave the left edge free, except for the Widgets button.
                    var widgets = advanced != null && advanced.GetValue("TaskbarDa") is int da && da != 0;
                    return (int)((widgets ? 200 : 8) * scale);
                }
            }
            // Left-aligned icons: sit just left of the notification area.
            var tray = Native.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
            if (tray != IntPtr.Zero && Native.GetWindowRect(tray, out var trayRect) && trayRect.Width > 0)
            {
                return Math.Max(0, trayRect.Left - window.Left - width - (int)(8 * scale));
            }
            return Math.Max(0, client.Width - width - (int)(320 * scale));
        }

        private static bool ReadLightTheme()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                return key != null && key.GetValue("SystemUsesLightTheme") is int light && light != 0;
            }
        }

        private void DisposeBand()
        {
            _popup.Hide();
            _band?.Dispose();
            _band = null;
        }

        #endregion

        #region Interaction

        private void ShowPopup()
        {
            _hoverTimer.Stop();
            if (_band == null || !(_hovering || _popup.Visible)) return;
            var scale = _band.IsAlive ? Native.GetDpiForWindow(_band.Host) / 96f : 1f;
            _popup.ShowAbove(_bandScreenBounds, new PopupModel
            {
                Snapshot = _snapshot,
                Offline = Offline,
                LightTheme = _lightTheme,
                Refreshing = _manualRefreshing,
                VisibleIds = VisibleProviderIds(),
                Expanded = new HashSet<string>(_options.Settings.Expanded),
                Menu = BuildMenu(),
                Scale = scale > 0 ? scale : 1f,
            });
            if (!_hideTimer.Enabled)
            {
                _awaySince = null;
                _hideTimer.Start();
            }
        }

        // The card stays while the pointer is on the band or on the card itself.
        private void HidePopupIfAway()
        {
            if (!_popup.Visible)
            {
                _hideTimer.Stop();
                return;
            }
            var cursor = Cursor.Position;
            if (_popup.Bounds.Contains(cursor) || _bandScreenBounds.Contains(cursor))
            {
                _awaySince = null;
                return;
            }
            if (_awaySince == null) _awaySince = DateTime.UtcNow;
            if (DateTime.UtcNow - _awaySince.Value < HideAfter) return;
            _hideTimer.Stop();
            _hovering = false;
            _popup.Hide();
        }

        // The card's menu page: provider picker (at most two fit), then the commands.
        private List<MenuEntry> BuildMenu()
        {
            var entries = new List<MenuEntry>();
            var selected = VisibleProviderIds();
            entries.Add(new MenuEntry { Kind = MenuKind.Header, Text = "표시 항목 (최대 " + MaxVisibleProviders + "개)" });
            foreach (var provider in PickerProviders())
            {
                var isChecked = selected.Contains(provider.Key);
                entries.Add(new MenuEntry
                {
                    Id = "provider:" + provider.Key,
                    Text = provider.Value,
                    Kind = MenuKind.Check,
                    On = isChecked,
                    // When full, one must be unchecked first; the last row cannot be removed.
                    Enabled = isChecked ? selected.Count > 1 : selected.Count < MaxVisibleProviders,
                });
            }
            entries.Add(new MenuEntry { Kind = MenuKind.Separator });
            entries.Add(new MenuEntry { Id = "dashboard", Text = "대시보드 열기" });
            entries.Add(new MenuEntry { Id = "prices", Text = "모델 가격" });
            entries.Add(new MenuEntry { Id = "start-service", Text = "서비스 시작" });
            entries.Add(new MenuEntry { Kind = MenuKind.Separator });
            entries.Add(new MenuEntry
            {
                Id = "agy-renew",
                Text = "AGY 로그인 자동 갱신",
                Kind = MenuKind.Switch,
                On = _snapshot?.AgyAutoRenew ?? false,
                // The option lives in the service.
                Enabled = _snapshot != null && !Offline,
            });
            entries.Add(new MenuEntry { Kind = MenuKind.Separator });
            entries.Add(new MenuEntry { Id = "exit", Text = "작업 표시줄 표시 종료" });
            return entries;
        }

        private async void HandleAction(string id)
        {
            try
            {
                if (id == "refresh") await ManualRefreshAsync();
                else if (id == "dashboard") OpenUrl("/");
                else if (id == "prices") OpenUrl("/prices.html");
                else if (id == "start-service") StartService();
                else if (id == "exit") ExitThread();
                else if (id == "agy-renew") await SetAgyAutoRenewAsync(!(_snapshot?.AgyAutoRenew ?? false));
                else if (id.StartsWith("provider:", StringComparison.Ordinal)) ToggleProvider(id.Substring("provider:".Length));
                else if (id.StartsWith("expand:", StringComparison.Ordinal)) ToggleExpanded(id.Substring("expand:".Length));
            }
            catch (Exception error)
            {
                Log(error);
            }
        }

        private void ToggleExpanded(string id)
        {
            var expanded = _options.Settings.Expanded;
            if (!expanded.Remove(id)) expanded.Add(id);
            _options.Settings.Save();
            ShowPopup();
        }

        // The renewal itself runs in the service, so the switch is saved there.
        private async Task SetAgyAutoRenewAsync(bool on)
        {
            try
            {
                var json = new JavaScriptSerializer().Serialize(new Dictionary<string, object> { ["agyAutoRenew"] = on });
                using (var request = new HttpRequestMessage(HttpMethod.Put, _options.BaseUrl + "/api/settings")
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                })
                using (var response = await _http.SendAsync(request))
                {
                    response.EnsureSuccessStatusCode();
                }
                if (_snapshot != null) _snapshot.AgyAutoRenew = on;
            }
            catch (Exception error) when (error is HttpRequestException || error is TaskCanceledException)
            {
                // Service down: the switch keeps showing the value the service last reported.
            }
            if (_popup.Visible) ShowPopup();
        }

        private IEnumerable<KeyValuePair<string, string>> PickerProviders()
        {
            var seen = new HashSet<string>();
            if (_snapshot != null)
            {
                foreach (var provider in _snapshot.Providers.Where(item => !string.IsNullOrEmpty(item.Id)))
                {
                    if (seen.Add(provider.Id)) yield return new KeyValuePair<string, string>(provider.Id, provider.Label);
                }
            }
            foreach (var known in KnownProviders)
            {
                if (seen.Add(known[0])) yield return new KeyValuePair<string, string>(known[0], known[1]);
            }
        }

        // The saved choice or, until the user picks, the first providers with recent usage.
        private List<string> VisibleProviderIds()
        {
            if (_options.Settings.Providers != null && _options.Settings.Providers.Count > 0)
            {
                return _options.Settings.Providers.Take(MaxVisibleProviders).ToList();
            }
            var used = _snapshot?.Providers.Where(item => item.HasUsage).Select(item => item.Id).Take(MaxVisibleProviders).ToList();
            return used != null && used.Count > 0 ? used : new List<string> { "claude" };
        }

        private void ToggleProvider(string id)
        {
            var selected = VisibleProviderIds();
            if (selected.Contains(id))
            {
                if (selected.Count > 1) selected.Remove(id);
            }
            else if (selected.Count < MaxVisibleProviders)
            {
                selected.Add(id);
            }
            _options.Settings.Providers = selected;
            _options.Settings.Save();
            Redraw();
            if (_popup.Visible) ShowPopup();
        }

        private void ShowMenu()
        {
            if (_band == null) return;
            _hovering = true;
            _hoverTimer.Stop();
            _popup.ShowPage(PopupPage.Menu, _popup.Visible);
            ShowPopup();
        }

        private void OpenUrl(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo(_options.BaseUrl + path) { UseShellExecute = true });
            }
            catch (Exception error)
            {
                Log(error);
            }
        }

        private void StartService()
        {
            if (string.IsNullOrEmpty(_options.Root)) return;
            try
            {
                var script = Path.Combine(_options.Root, "scripts", "Ensure-Monitor.ps1");
                Process.Start(new ProcessStartInfo("powershell.exe",
                    "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\" -NoTaskbar")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
            }
            catch (Exception error)
            {
                Log(error);
            }
        }

        #endregion

        private void Guard(Action action)
        {
            try { action(); }
            catch (Exception error) { Log(error); }
        }

        public static void Log(Exception error)
        {
            try
            {
                var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentUsageMonitor");
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, "taskbar-error.log"), DateTime.Now.ToString("s") + " " + error + Environment.NewLine);
            }
            catch (IOException)
            {
                // Logging must never take the indicator down.
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _refreshTimer.Dispose();
                _layoutTimer.Dispose();
                _hoverTimer.Dispose();
                _hideTimer.Dispose();
                _spinnerTimer.Dispose();
                _refreshHttp.Dispose();
                DisposeBand();
                _popup.Dispose();
                _renderer.Dispose();
                _http.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class TaskbarSettings
    {
        // Logical pixels from the taskbar's left edge; overrides automatic placement.
        public double? OffsetX;
        // Provider ids shown on the band; null until the user picks in the right-click menu.
        public List<string> Providers;
        // Provider ids whose extra windows are unfolded on the card.
        public List<string> Expanded = new List<string>();

        private string _path;
        // Every key from the file, so saving the picker keeps settings this version does not know.
        private Dictionary<string, object> _values = new Dictionary<string, object>();

        public static TaskbarSettings Load(string path)
        {
            var settings = new TaskbarSettings { _path = path };
            try
            {
                if (!File.Exists(path)) return settings;
                if (!(new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path)) is Dictionary<string, object> values)) return settings;
                settings._values = values;
                if (values.TryGetValue("offsetX", out var offset) && offset != null)
                {
                    settings.OffsetX = Convert.ToDouble(offset);
                }
                if (values.TryGetValue("providers", out var providers) && providers is System.Collections.IEnumerable list && !(providers is string))
                {
                    settings.Providers = list.OfType<string>().ToList();
                }
                if (values.TryGetValue("expanded", out var expanded) && expanded is System.Collections.IEnumerable open && !(expanded is string))
                {
                    settings.Expanded = open.OfType<string>().ToList();
                }
            }
            catch (Exception error)
            {
                TaskbarApp.Log(error);
            }
            return settings;
        }

        public void Save()
        {
            if (string.IsNullOrEmpty(_path)) return;
            try
            {
                if (Providers != null) _values["providers"] = Providers.ToArray();
                _values["expanded"] = Expanded.ToArray();
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                File.WriteAllText(_path, new JavaScriptSerializer().Serialize(_values));
            }
            catch (Exception error)
            {
                TaskbarApp.Log(error);
            }
        }
    }

    internal sealed class Options
    {
        public string BaseUrl = "http://127.0.0.1:47831";
        public string Root;
        public TaskbarSettings Settings;

        public static Options Parse(string[] args)
        {
            var options = new Options();
            for (var index = 0; index + 1 < args.Length; index++)
            {
                if (args[index] == "--port" && int.TryParse(args[index + 1], out var port)) options.BaseUrl = "http://127.0.0.1:" + port;
                if (args[index] == "--root") options.Root = args[index + 1];
            }
            var stateRoot = Environment.GetEnvironmentVariable("AGENT_USAGE_MONITOR_STATE_ROOT");
            if (string.IsNullOrEmpty(stateRoot))
            {
                stateRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agent-usage-monitor");
            }
            options.Settings = TaskbarSettings.Load(Path.Combine(stateRoot, "taskbar.json"));
            return options;
        }
    }
}
