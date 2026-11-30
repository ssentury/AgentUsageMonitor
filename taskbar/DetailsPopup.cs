using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace AgentUsageTaskbar
{
    internal enum PopupPage { Main, Menu }

    internal enum MenuKind { Command, Check, Switch, Header, Separator }

    // One row on the card's menu page.
    internal sealed class MenuEntry
    {
        public string Id;
        public string Text;
        public MenuKind Kind = MenuKind.Command;
        public bool On;
        public bool Enabled = true;
    }

    // Everything the card shows; rebuilt by TaskbarApp on every refresh.
    internal sealed class PopupModel
    {
        public UsageSnapshot Snapshot;
        public bool Offline;
        public bool LightTheme;
        public bool Refreshing;
        public ICollection<string> VisibleIds;
        // Provider ids whose extra windows (model-specific, extra usage) are unfolded.
        public ICollection<string> Expanded = new HashSet<string>();
        public List<MenuEntry> Menu = new List<MenuEntry>();
        public float Scale = 1;
    }

    // A clickable area on the painted card.
    internal sealed class HotSpot
    {
        public RectangleF Rect;
        public string Id;
    }

    // Hover card above the taskbar: one gauge per usage window, a footer with refresh and menu
    // buttons, and a menu page that slides in from the right. Everything is painted into a bitmap
    // (controls included) so the layout stays fixed while values tick every second; clicks are
    // matched against the hot spots recorded while painting.
    internal sealed class DetailsPopup : Form
    {
        private const double SlideMilliseconds = 220;

        private readonly Timer _slideTimer = new Timer { Interval = 15 };
        private Bitmap _image;
        private List<HotSpot> _spots = new List<HotSpot>();
        private PopupModel _model;
        private Rectangle _anchor;
        private PopupPage _page = PopupPage.Main;
        private string _hover;
        private string _pressed;

        private PopupPage _slideFrom;
        private DateTime _slideStart;
        private Bitmap _fromImage, _toImage;

        // Raised for clicks the card does not handle itself (everything but menu/back).
        public event EventHandler<string> ActionClicked;

        public DetailsPopup()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            _slideTimer.Tick += (s, e) => SlideStep();
        }

        public PopupPage Page => _page;

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
                parameters.ClassStyle |= Native.CS_DROPSHADOW;
                return parameters;
            }
        }

        protected override void WndProc(ref Message message)
        {
            // Clicking a button must not take focus from the window the user is working in.
            if (message.Msg == Native.WM_MOUSEACTIVATE)
            {
                message.Result = (IntPtr)Native.MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            var corner = Native.DWMWCP_ROUND;
            try { Native.DwmSetWindowAttribute(Handle, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int)); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        public void ShowAbove(Rectangle anchor, PopupModel model)
        {
            _anchor = anchor;
            _model = model;
            BackColor = Palette.For(model.LightTheme).Background;
            if (IsHandleCreated)
            {
                // Windows 11 draws the rounded outline; match it to the theme.
                var border = ColorTranslator.ToWin32(Palette.For(model.LightTheme).Border);
                try { Native.DwmSetWindowAttribute(Handle, Native.DWMWA_BORDER_COLOR, ref border, sizeof(int)); }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
            }
            if (Sliding)
            {
                RenderSlidePages();
                SlideStep();
            }
            else
            {
                Present();
            }
            if (!Visible) Show();
        }

        // Switches between the usage page and the menu page; the menu comes in from the right.
        public void ShowPage(PopupPage page, bool animate)
        {
            if (page == _page && !Sliding) return;
            var from = _page;
            _page = page;
            _hover = null;
            _pressed = null;
            StopSlide();
            if (_model == null) return;
            if (!animate || !Visible)
            {
                Present();
                return;
            }
            _slideFrom = from;
            RenderSlidePages();
            _slideStart = DateTime.UtcNow;
            _slideTimer.Start();
            SlideStep();
        }

        private bool Sliding => _slideTimer.Enabled;

        private void Present()
        {
            var image = Render(_model, _page, _hover, DateTime.Now, out var spots);
            SetImage(image);
            _spots = spots;
        }

        private void SetImage(Bitmap image)
        {
            _image?.Dispose();
            _image = image;
            var scale = _model?.Scale > 0 ? _model.Scale : 1f;
            var screen = Screen.FromRectangle(_anchor).Bounds;
            var x = Math.Max(screen.Left + 4, Math.Min(_anchor.Left, screen.Right - image.Width - 4));
            Bounds = new Rectangle(x, _anchor.Top - image.Height - (int)(8 * scale), image.Width, image.Height);
            Invalidate();
        }

        private void RenderSlidePages()
        {
            _fromImage?.Dispose();
            _toImage?.Dispose();
            _fromImage = Render(_model, _slideFrom, null, DateTime.Now, out _);
            _toImage = Render(_model, _page, null, DateTime.Now, out _);
        }

        private void SlideStep()
        {
            if (_fromImage == null || _toImage == null) return;
            var t = (DateTime.UtcNow - _slideStart).TotalMilliseconds / SlideMilliseconds;
            if (t >= 1)
            {
                StopSlide();
                Present();
                return;
            }
            var eased = 1 - Math.Pow(1 - Math.Max(0, t), 3);
            var width = _toImage.Width;
            var height = (int)Math.Round(_fromImage.Height + (_toImage.Height - _fromImage.Height) * eased);
            // Going to the menu, both pages move left; coming back, both move right.
            var direction = _page == PopupPage.Menu ? 1 : -1;
            var frame = new Bitmap(width, height, PixelFormat.Format32bppRgb);
            frame.SetResolution(96f, 96f);
            using (var graphics = Graphics.FromImage(frame))
            {
                graphics.Clear(Palette.For(_model.LightTheme).Background);
                var offset = (int)Math.Round(eased * width);
                graphics.DrawImage(_fromImage, new Rectangle(-direction * offset, 0, _fromImage.Width, _fromImage.Height));
                graphics.DrawImage(_toImage, new Rectangle(direction * (width - offset), 0, _toImage.Width, _toImage.Height));
            }
            _spots = new List<HotSpot>();
            SetImage(frame);
            Update();
        }

        private void StopSlide()
        {
            _slideTimer.Stop();
            _fromImage?.Dispose();
            _toImage?.Dispose();
            _fromImage = _toImage = null;
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) return;
            // The card always opens on the usage page.
            StopSlide();
            _page = PopupPage.Main;
            _hover = null;
            _pressed = null;
        }

        private string Hit(Point point)
        {
            if (Sliding) return null;
            return _spots.LastOrDefault(spot => spot.Rect.Contains(point))?.Id;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var id = Hit(e.Location);
            Cursor = id != null ? Cursors.Hand : Cursors.Default;
            if (id == _hover || Sliding) return;
            _hover = id;
            Present();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hover == null) return;
            _hover = null;
            if (Visible && !Sliding && _model != null) Present();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) _pressed = Hit(e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            var id = Hit(e.Location);
            var pressed = _pressed;
            _pressed = null;
            if (id == null || id != pressed) return;
            if (id == "menu") ShowPage(PopupPage.Menu, true);
            else if (id == "back") ShowPage(PopupPage.Main, true);
            else ActionClicked?.Invoke(this, id);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (_image == null) base.OnPaintBackground(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // Explicit size: DrawImageUnscaled would rescale by the bitmap's DPI on high-DPI monitors.
            if (_image != null) e.Graphics.DrawImage(_image, new Rectangle(0, 0, _image.Width, _image.Height));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                StopSlide();
                _slideTimer.Dispose();
                _image?.Dispose();
            }
            base.Dispose(disposing);
        }

        // Windows always visible on the card; the rest (model-specific windows, extra usage)
        // folds under the chevron next to the provider name.
        internal static bool IsMainWindow(string window) => window == "5h" || window == "7d" || window == "30d";

        // Pure rendering so the card can be checked without a taskbar (see TASKBAR.md).
        internal static Bitmap Render(PopupModel model, PopupPage page, string hover, DateTime now, out List<HotSpot> spots)
        {
            var scale = model.Scale > 0 ? model.Scale : 1;
            using (var card = new Card(Palette.For(model.LightTheme), scale, now, hover))
            {
                int height;
                using (var probe = new Bitmap(1, 1))
                using (var graphics = Graphics.FromImage(probe))
                {
                    height = card.Paint(graphics, model, page);
                }
                var bitmap = new Bitmap(card.Width, height, PixelFormat.Format32bppRgb);
                bitmap.SetResolution(96f, 96f);
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.Clear(card.Colors.Background);
                    card.Paint(graphics, model, page);
                }
                spots = card.Spots;
                return bitmap;
            }
        }

        private sealed class Palette
        {
            public Color Background, Foreground, Muted, Track, Divider, Border;

            private static readonly Palette Light = new Palette
            {
                Background = Color.FromArgb(249, 249, 249),
                Foreground = Color.FromArgb(28, 28, 28),
                Muted = Color.FromArgb(104, 104, 104),
                Track = Color.FromArgb(226, 226, 226),
                Divider = Color.FromArgb(229, 229, 229),
                Border = Color.FromArgb(214, 214, 214),
            };

            private static readonly Palette Dark = new Palette
            {
                Background = Color.FromArgb(36, 36, 36),
                Foreground = Color.FromArgb(242, 242, 242),
                Muted = Color.FromArgb(160, 160, 160),
                Track = Color.FromArgb(62, 62, 62),
                Divider = Color.FromArgb(56, 56, 56),
                Border = Color.FromArgb(70, 70, 70),
            };

            public static Palette For(bool light) => light ? Light : Dark;
        }

        // One layout pass that both measures and draws; the probe pass draws into a 1x1 bitmap.
        private sealed class Card : IDisposable
        {
            public readonly Palette Colors;
            public readonly int Width;
            public List<HotSpot> Spots = new List<HotSpot>();
            private readonly float _scale;
            private readonly DateTime _now;
            private readonly string _hover;
            private readonly Font _title, _body, _bodyBold, _small, _pill;
            private readonly float _padding;
            private Graphics _g;
            private float _y;

            public Card(Palette colors, float scale, DateTime now, string hover)
            {
                Colors = colors;
                _scale = scale;
                _now = now;
                _hover = hover;
                Width = (int)Math.Round(312 * scale);
                _padding = 16 * scale;
                _title = new Font("Segoe UI Semibold", 14f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                _body = new Font("Segoe UI", 12.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                _bodyBold = new Font("Segoe UI Semibold", 12.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                _small = new Font("Segoe UI", 11.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                _pill = new Font("Segoe UI Semibold", 11f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            }

            private float S(float value) => value * _scale;
            private float Left => _padding;
            private float Right => Width - _padding;
            private bool IsLight => Colors == Palette.For(true);

            public int Paint(Graphics graphics, PopupModel model, PopupPage page)
            {
                _g = graphics;
                _g.PageUnit = GraphicsUnit.Pixel;
                _g.SmoothingMode = SmoothingMode.AntiAlias;
                // The card is opaque, so ClearType can blend against the real background.
                _g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                Spots = new List<HotSpot>();
                _y = S(14);
                if (page == PopupPage.Menu) PaintMenu(model);
                else PaintMain(model);
                return (int)Math.Ceiling(_y);
            }

            #region Usage page

            private void PaintMain(PopupModel model)
            {
                var snapshot = model.Snapshot;
                if (model.Offline || snapshot == null)
                {
                    Header("Agent Usage", Colors.Muted, Colors.Muted, "꺼짐", BandRenderer.DangerColor, null, false);
                    _y += S(6);
                    Wrapped("모니터 서비스에 연결할 수 없습니다.", _body, Colors.Foreground);
                    Wrapped("메뉴 → '서비스 시작'으로 다시 켤 수 있습니다.", _small, Colors.Muted);
                }
                else
                {
                    var providers = BandRenderer.VisibleProviders(snapshot, model.VisibleIds).ToList();
                    for (var index = 0; index < providers.Count; index++)
                    {
                        if (index > 0) Divider();
                        Provider(providers[index], model.Refreshing, model.Expanded.Contains(providers[index].Id));
                    }
                    if (providers.Count == 0) Wrapped("표시할 항목이 없습니다. 메뉴에서 고르세요.", _body, Colors.Muted);
                }

                Divider();
                Footer(model.Refreshing);
                _y += S(12);
            }

            private void Provider(ProviderInfo provider, bool refreshing, bool expanded)
            {
                var accent = BandRenderer.ProviderColor(provider, Colors.Foreground);
                string status = null;
                var statusColor = Colors.Muted;
                if (provider.LimitStatus == "needs-cli") { status = "로그인 필요"; statusColor = BandRenderer.WarnColor; }
                else if (provider.LimitStatus == "error") { status = "조회 실패"; statusColor = BandRenderer.DangerColor; }
                else if (provider.Active) { status = "사용 중"; statusColor = BandRenderer.ActiveColor; }
                else if (provider.HasUsage) { status = "대기"; }
                var extra = provider.Limits.Where(item => !IsMainWindow(item.Window)).ToList();
                Header(provider.Label, accent, provider.Active ? BandRenderer.ActiveColor : accent, status, statusColor,
                    extra.Count > 0 ? "expand:" + provider.Id : null, expanded);

                // Providers without local logs (AGY) have plan usage only, no API-equivalent spend.
                if (provider.HasUsage)
                {
                    var x = Left;
                    x = Run("오늘 ", _small, Colors.Muted, x);
                    x = Run(BandRenderer.Money(provider.TodayUsd), _bodyBold, Colors.Foreground, x);
                    x = Run("   최근 30초 ", _small, Colors.Muted, x);
                    x = Run(BandRenderer.Money(provider.UsdPer30s), _bodyBold, Colors.Foreground, x);
                    Text("API 환산", _small, Colors.Muted, Right - Measure("API 환산", _small).Width, _y + Baseline(_bodyBold) - Baseline(_small));
                    _y += LineHeight(_bodyBold) + S(2);
                    if (provider.Unpriced) Wrapped("가격 미설정 모델이 있어 일부 비용이 빠졌습니다.", _small, BandRenderer.WarnColor);
                }

                _y += S(6);
                var fiveHour = provider.Limits.FirstOrDefault(item => item.Window == "5h");
                foreach (var limit in provider.Limits.Where(item => IsMainWindow(item.Window) || expanded))
                {
                    Gauge(limit, accent, refreshing, limit == fiveHour ? provider.ExhaustSeconds : null);
                }

                if (provider.LimitStatus == "needs-cli" && provider.Id != "claude" && !string.IsNullOrEmpty(provider.LimitMessage))
                {
                    Notice(provider.LimitMessage, null, BandRenderer.WarnColor);
                }
                else if (provider.LimitStatus == "needs-cli")
                {
                    Notice("CLI 로그인이 만료되었습니다.", "사용량 %를 다시 읽으려면 터미널에서 'claude'를 한 번 실행하세요.", BandRenderer.WarnColor);
                }
                else if (provider.LimitStatus == "error")
                {
                    Notice("사용량 % 조회에 실패했습니다.", "잠시 후 다시 시도합니다.", BandRenderer.DangerColor);
                }
                else if (!string.IsNullOrEmpty(provider.LimitMessage))
                {
                    Wrapped(provider.LimitMessage, _small, Colors.Muted);
                }
                else if (provider.Limits.Count == 0)
                {
                    Wrapped("사용량 %가 아직 보고되지 않았습니다.", _small, Colors.Muted);
                }
            }

            // expandId: hot spot id of the fold chevron drawn right after the label, or null for none.
            private void Header(string label, Color accent, Color dot, string status, Color statusColor, string expandId, bool expanded)
            {
                var height = LineHeight(_title);
                var dotSize = S(8);
                using (var brush = new SolidBrush(dot))
                {
                    _g.FillEllipse(brush, Left, _y + (height - dotSize) / 2f, dotSize, dotSize);
                }
                var labelX = Left + dotSize + S(8);
                Text(label, _title, accent, labelX, _y);
                if (expandId != null)
                {
                    var size = S(22);
                    var box = new RectangleF(labelX + Measure(label, _title).Width + S(4), _y + (height - size) / 2f, size, size);
                    var hovered = _hover == expandId;
                    if (hovered) FillRounded(box, S(6), HoverFill());
                    Chevron(box, expanded ? -1 : 1, hovered ? Colors.Foreground : Colors.Muted);
                    AddSpot(expandId, box);
                }
                if (!string.IsNullOrEmpty(status))
                {
                    var size = Measure(status, _pill);
                    var pillHeight = size.Height + S(4);
                    var pillWidth = size.Width + S(16);
                    var rect = new RectangleF(Right - pillWidth, _y + (height - pillHeight) / 2f, pillWidth, pillHeight);
                    using (var path = Rounded(rect, pillHeight / 2f))
                    using (var brush = new SolidBrush(Mix(Colors.Background, statusColor, IsLight ? 0.14 : 0.2)))
                    {
                        _g.FillPath(brush, path);
                        Text(status, _pill, statusColor, rect.Left + S(8), rect.Top + (pillHeight - size.Height) / 2f, brush.Color);
                    }
                }
                _y += height + S(4);
            }

            private void Gauge(LimitInfo limit, Color accent, bool refreshing, double? exhaustSeconds)
            {
                var dim = limit.Stale || refreshing;
                var level = BandRenderer.LevelColor(limit.UsedPercent, accent);
                var valueColor = dim ? Colors.Muted : limit.UsedPercent >= 70 ? level : Colors.Foreground;

                var name = WindowName(limit.Window);
                Text(name, _body, dim || limit.Disabled ? Colors.Muted : Colors.Foreground, Left, _y + Baseline(_bodyBold) - Baseline(_body));
                var percent = limit.Disabled ? "사용 안 함" : Percent(limit.UsedPercent);
                var percentFont = limit.Disabled ? _small : _bodyBold;
                Text(percent, percentFont, limit.Disabled ? Colors.Muted : valueColor, Right - Measure(percent, percentFont).Width,
                    _y + Baseline(_bodyBold) - Baseline(percentFont));
                _y += LineHeight(_bodyBold) + S(3);

                var bar = new RectangleF(Left, _y, Right - Left, S(6));
                Bar(bar, limit.Disabled ? 0 : limit.UsedPercent / 100.0, dim ? Colors.Muted : level, dim ? 0 : limit.RecentPercent / 100.0);
                var remaining = limit.ResetsAt.HasValue ? limit.ResetsAt.Value - _now : (TimeSpan?)null;
                if (remaining.HasValue && limit.WindowMinutes.HasValue && limit.WindowMinutes.Value > 0)
                {
                    // Even pace: where the fill would be if usage spread evenly over the window.
                    var elapsed = 1 - remaining.Value.TotalMinutes / limit.WindowMinutes.Value;
                    if (elapsed > 0.01 && elapsed < 0.99) PaceTick(bar, elapsed);
                }
                _y += bar.Height + S(4);

                if (!limit.Disabled && (remaining.HasValue || limit.Stale))
                {
                    var left = remaining.HasValue ? "↻ " + Duration(remaining.Value) + " 후 초기화" : "초기화 시각 없음";
                    if (limit.Stale) left += " · 마지막 값";
                    Text(left, _small, Colors.Muted, Left, _y);
                    if (limit.ResetsAt.HasValue)
                    {
                        var stamp = limit.ResetsAt.Value.ToString("M'/'d (ddd) HH:mm", CultureInfo.GetCultureInfo("ko-KR"));
                        Text(stamp, _small, Colors.Muted, Right - Measure(stamp, _small).Width, _y);
                    }
                    _y += LineHeight(_small);
                }
                if (exhaustSeconds.HasValue && remaining.HasValue && !dim && exhaustSeconds.Value < remaining.Value.TotalSeconds)
                {
                    var color = exhaustSeconds.Value < 3600 ? BandRenderer.DangerColor : BandRenderer.WarnColor;
                    Text("⚡ 지금 속도면 " + Duration(TimeSpan.FromSeconds(exhaustSeconds.Value)) + " 후 한도 도달", _small, color, Left, _y);
                    _y += LineHeight(_small);
                }
                _y += S(9);
            }

            // Refresh button on the left, menu button on the right.
            private void Footer(bool refreshing)
            {
                var height = S(30);
                var refreshText = refreshing ? "새로고침 중…" : "지금 새로고침";
                var refreshWidth = Measure(refreshText, _body).Width + S(24);
                var refresh = new RectangleF(Left - S(4), _y, refreshWidth, height);
                Button(refresh, refreshing ? null : "refresh", refreshText, null);

                var menuText = "메뉴";
                var menuWidth = Measure(menuText, _body).Width + S(24) + S(18);
                var menu = new RectangleF(Right + S(4) - menuWidth, _y, menuWidth, height);
                Button(menu, "menu", menuText, MenuIcon);
                _y += height;
            }

            // A soft filled button; id null draws it disabled.
            private void Button(RectangleF rect, string id, string text, Action<RectangleF, Color> icon)
            {
                var hovered = id != null && _hover == id;
                var fill = id == null ? Mix(Colors.Background, Colors.Foreground, 0.04)
                    : Mix(Colors.Background, Colors.Foreground, hovered ? 0.13 : 0.07);
                FillRounded(rect, S(6), fill);
                var color = id == null ? Colors.Muted : Colors.Foreground;
                var textWidth = Measure(text, _body).Width;
                var iconWidth = icon != null ? S(18) : 0;
                var x = rect.Left + (rect.Width - textWidth - iconWidth) / 2f;
                if (icon != null)
                {
                    icon(new RectangleF(x, rect.Top + (rect.Height - S(12)) / 2f, S(12), S(12)), color);
                    x += iconWidth;
                }
                Text(text, _body, color, x, rect.Top + (rect.Height - LineHeight(_body)) / 2f, fill);
                if (id != null) AddSpot(id, rect);
            }

            private void MenuIcon(RectangleF box, Color color)
            {
                using (var pen = new Pen(color, Math.Max(1f, S(1.4f))) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    for (var line = 0; line < 3; line++)
                    {
                        var y = box.Top + S(2) + line * S(4);
                        _g.DrawLine(pen, box.Left + S(1), y, box.Right - S(1), y);
                    }
                }
            }

            #endregion

            #region Menu page

            private void PaintMenu(PopupModel model)
            {
                // Back control: chevron and title form one button.
                var height = LineHeight(_title) + S(8);
                var title = "메뉴";
                var back = new RectangleF(Left - S(6), _y - S(4), S(22) + Measure(title, _title).Width + S(14), height);
                var hovered = _hover == "back";
                if (hovered) FillRounded(back, S(6), HoverFill());
                var chevron = new RectangleF(back.Left + S(2), back.Top + (back.Height - S(22)) / 2f, S(22), S(22));
                SideChevron(chevron, hovered ? Colors.Foreground : Colors.Muted);
                Text(title, _title, Colors.Foreground, chevron.Right + S(2), back.Top + (back.Height - LineHeight(_title)) / 2f,
                    hovered ? HoverFill() : (Color?)null);
                AddSpot("back", back);
                _y = back.Bottom + S(8);

                foreach (var entry in model.Menu)
                {
                    switch (entry.Kind)
                    {
                        case MenuKind.Header:
                            _y += S(2);
                            Text(entry.Text, _small, Colors.Muted, Left, _y);
                            _y += LineHeight(_small) + S(4);
                            break;
                        case MenuKind.Separator:
                            _y += S(2);
                            using (var pen = new Pen(Colors.Divider, Math.Max(1f, S(1))))
                            {
                                _g.DrawLine(pen, Left, _y, Right, _y);
                            }
                            _y += S(7);
                            break;
                        default:
                            MenuRow(entry);
                            break;
                    }
                }
                _y += S(8);
            }

            private void MenuRow(MenuEntry entry)
            {
                var row = new RectangleF(Left - S(6), _y, Right - Left + S(12), S(30));
                var hovered = entry.Enabled && _hover == entry.Id;
                var back = hovered ? HoverFill() : Colors.Background;
                if (hovered) FillRounded(row, S(6), back);
                var color = entry.Enabled ? Colors.Foreground : Colors.Muted;
                var x = Left;
                if (entry.Kind == MenuKind.Check)
                {
                    var box = new RectangleF(x, row.Top + (row.Height - S(14)) / 2f, S(14), S(14));
                    CheckBox(box, entry.On, entry.Enabled);
                    x = box.Right + S(10);
                }
                Text(entry.Text, _body, color, x, row.Top + (row.Height - LineHeight(_body)) / 2f, back);
                if (entry.Kind == MenuKind.Switch)
                {
                    var toggle = new RectangleF(Right - S(30), row.Top + (row.Height - S(16)) / 2f, S(30), S(16));
                    Switch(toggle, entry.On);
                }
                if (entry.Enabled) AddSpot(entry.Id, row);
                _y = row.Bottom + S(2);
            }

            private void CheckBox(RectangleF box, bool on, bool enabled)
            {
                var accent = enabled ? BandRenderer.ActiveColor : Colors.Muted;
                if (on)
                {
                    FillRounded(box, S(3), accent);
                    using (var pen = new Pen(Color.White, Math.Max(1f, S(1.6f))) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    {
                        _g.DrawLines(pen, new[]
                        {
                            new PointF(box.Left + box.Width * 0.24f, box.Top + box.Height * 0.52f),
                            new PointF(box.Left + box.Width * 0.43f, box.Top + box.Height * 0.70f),
                            new PointF(box.Left + box.Width * 0.76f, box.Top + box.Height * 0.32f),
                        });
                    }
                    return;
                }
                using (var path = Rounded(box, S(3)))
                using (var pen = new Pen(enabled ? Colors.Muted : Colors.Track, Math.Max(1f, S(1.2f))))
                {
                    _g.DrawPath(pen, path);
                }
            }

            private void Switch(RectangleF track, bool on)
            {
                FillRounded(track, track.Height / 2f, on ? BandRenderer.ActiveColor : Colors.Track);
                var knob = track.Height - S(4);
                var x = on ? track.Right - S(2) - knob : track.Left + S(2);
                using (var brush = new SolidBrush(on ? Color.White : Colors.Muted))
                {
                    _g.FillEllipse(brush, x, track.Top + S(2), knob, knob);
                }
            }

            #endregion

            #region Drawing helpers

            private void AddSpot(string id, RectangleF rect) => Spots.Add(new HotSpot { Id = id, Rect = rect });

            private Color HoverFill() => Mix(Colors.Background, Colors.Foreground, IsLight ? 0.07 : 0.1);

            private void FillRounded(RectangleF rect, float radius, Color color)
            {
                using (var path = Rounded(rect, radius))
                using (var brush = new SolidBrush(color))
                {
                    _g.FillPath(brush, path);
                }
            }

            // A small V; direction 1 points down, -1 points up.
            private void Chevron(RectangleF box, int direction, Color color)
            {
                var cx = box.Left + box.Width / 2f;
                var cy = box.Top + box.Height / 2f;
                var w = S(4.5f);
                var h = S(2.5f) * direction;
                using (var pen = new Pen(color, Math.Max(1f, S(1.5f))) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    _g.DrawLines(pen, new[] { new PointF(cx - w, cy - h), new PointF(cx, cy + h), new PointF(cx + w, cy - h) });
                }
            }

            // A small < for the back control.
            private void SideChevron(RectangleF box, Color color)
            {
                var cx = box.Left + box.Width / 2f;
                var cy = box.Top + box.Height / 2f;
                using (var pen = new Pen(color, Math.Max(1f, S(1.6f))) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    _g.DrawLines(pen, new[] { new PointF(cx + S(2.5f), cy - S(5)), new PointF(cx - S(2.5f), cy), new PointF(cx + S(2.5f), cy + S(5)) });
                }
            }

            private void Bar(RectangleF rect, double fraction, Color fill, double recent)
            {
                var radius = rect.Height / 2f;
                using (var path = Rounded(rect, radius))
                using (var brush = new SolidBrush(Colors.Track))
                {
                    _g.FillPath(brush, path);
                }
                var filled = (float)Math.Max(0, Math.Min(1, fraction)) * rect.Width;
                if (fraction > 0) filled = Math.Max(filled, rect.Height);
                if (filled <= 0) return;
                var fillRect = new RectangleF(rect.Left, rect.Top, filled, rect.Height);
                using (var path = Rounded(fillRect, radius))
                {
                    using (var brush = new LinearGradientBrush(new RectangleF(rect.Left - 1, rect.Top, Math.Max(2, filled) + 1, rect.Height),
                        Color.FromArgb(fill.A, Mix(fill, Colors.Background, 0.25)), fill, LinearGradientMode.Horizontal))
                    {
                        _g.FillPath(brush, path);
                    }
                    // Last 10 minutes of the fill drawn lighter, like the band's "recent damage".
                    var recentWidth = Math.Min(filled, (float)Math.Max(0, recent) * rect.Width);
                    if (recentWidth > 0)
                    {
                        recentWidth = Math.Max(recentWidth, Math.Min(filled, rect.Height * 1.5f));
                        var clip = _g.Clip;
                        _g.SetClip(path, CombineMode.Intersect);
                        using (var brush = new SolidBrush(Mix(fill, Color.White, 0.55)))
                        {
                            _g.FillRectangle(brush, rect.Left + filled - recentWidth, rect.Top, recentWidth, rect.Height);
                        }
                        _g.Clip = clip;
                    }
                }
            }

            private void PaceTick(RectangleF bar, double elapsed)
            {
                var x = bar.Left + (float)elapsed * bar.Width;
                using (var pen = new Pen(Colors.Foreground, Math.Max(1f, S(1.5f))))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    _g.DrawLine(pen, x, bar.Top - S(2), x, bar.Bottom + S(2));
                }
            }

            private void Notice(string message, string hint, Color color)
            {
                var stripe = new RectangleF(Left, _y, S(3), 0);
                var top = _y;
                var indent = S(10);
                _y += S(1);
                WrappedAt("⚠ " + message, _body, color, Left + indent);
                if (hint != null) WrappedAt(hint, _small, Colors.Muted, Left + indent);
                stripe.Height = _y - top;
                using (var brush = new SolidBrush(color))
                {
                    _g.FillRectangle(brush, stripe);
                }
                _y += S(8);
            }

            private void Divider()
            {
                _y += S(4);
                using (var pen = new Pen(Colors.Divider, Math.Max(1f, S(1))))
                {
                    _g.DrawLine(pen, Left, _y, Right, _y);
                }
                _y += S(12);
            }

            private void Wrapped(string text, Font font, Color color) => WrappedAt(text, font, color, Left);

            // GDI text (TextRenderer) spaces Korean fallback glyphs correctly, unlike GDI+ DrawString.
            private const TextFormatFlags LineFlags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.PreserveGraphicsTranslateTransform;
            private const TextFormatFlags WrapFlags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.PreserveGraphicsTranslateTransform;

            private void WrappedAt(string text, Font font, Color color, float x)
            {
                var width = (int)(Right - x);
                var size = TextRenderer.MeasureText(_g, text, font, new Size(width, int.MaxValue), WrapFlags);
                TextRenderer.DrawText(_g, text, font, new Rectangle((int)Math.Round(x), (int)Math.Round(_y), width, size.Height + 2), color, Colors.Background, WrapFlags);
                _y += size.Height + S(3);
            }

            // Draws text after x on the current line, sharing the baseline of the bold body font.
            private float Run(string text, Font font, Color color, float x)
            {
                Text(text, font, color, x, _y + Baseline(_bodyBold) - Baseline(font));
                return x + Measure(text, font).Width;
            }

            // The back color lets ClearType blend against the real background instead of black.
            private void Text(string text, Font font, Color color, float x, float y, Color? back = null)
            {
                TextRenderer.DrawText(_g, text, font, new Point((int)Math.Round(x), (int)Math.Round(y)), color, back ?? Colors.Background, LineFlags);
            }

            private SizeF Measure(string text, Font font)
            {
                return TextRenderer.MeasureText(_g, text, font, new Size(int.MaxValue, int.MaxValue), LineFlags);
            }

            // Korean falls back to a taller font, so measure a mixed string rather than trusting Font.Height.
            private float LineHeight(Font font) => Measure("Ag가", font).Height;

            private float Baseline(Font font)
            {
                var family = font.FontFamily;
                return font.Size * family.GetCellAscent(font.Style) / family.GetEmHeight(font.Style);
            }

            private static GraphicsPath Rounded(RectangleF rect, float radius)
            {
                var path = new GraphicsPath();
                radius = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2f);
                var d = radius * 2;
                if (d <= 0)
                {
                    path.AddRectangle(rect);
                    return path;
                }
                path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
                path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
                path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
                path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                return path;
            }

            private static Color Mix(Color a, Color b, double amount)
            {
                return Color.FromArgb(
                    (int)(a.R + (b.R - a.R) * amount),
                    (int)(a.G + (b.G - a.G) * amount),
                    (int)(a.B + (b.B - a.B) * amount));
            }

            private static string WindowName(string window)
            {
                if (window == "extra_usage") return "추가 사용량";
                return window.Replace('_', ' ');
            }

            private static string Percent(double value)
            {
                var rounded = value < 10 ? Math.Round(value, 1) : Math.Round(value);
                return rounded.ToString(CultureInfo.InvariantCulture) + "%";
            }

            private static string Duration(TimeSpan span)
            {
                var minutes = (int)Math.Ceiling(Math.Max(0, span.TotalMinutes));
                var days = minutes / 1440;
                var hours = minutes % 1440 / 60;
                var rest = minutes % 60;
                if (days > 0) return days + "일 " + hours + "시간";
                if (hours > 0) return hours + "시간 " + rest + "분";
                return rest + "분";
            }

            #endregion

            public void Dispose()
            {
                _title.Dispose();
                _body.Dispose();
                _bodyBold.Dispose();
                _small.Dispose();
                _pill.Dispose();
            }
        }
    }
}
