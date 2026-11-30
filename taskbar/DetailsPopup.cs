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
    // Hover card above the taskbar: one gauge per usage window with reset times and status notes.
    // Everything is painted into a bitmap so the layout stays fixed while values tick every second.
    internal sealed class DetailsPopup : Form
    {
        private Bitmap _image;

        public DetailsPopup()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
        }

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

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            var corner = Native.DWMWCP_ROUND;
            try { Native.DwmSetWindowAttribute(Handle, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int)); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        public void ShowAbove(Rectangle anchor, UsageSnapshot snapshot, bool offline, bool lightTheme, bool refreshing, ICollection<string> visibleIds, float scale)
        {
            var image = Render(snapshot, offline, lightTheme, refreshing, visibleIds, scale, DateTime.Now);
            _image?.Dispose();
            _image = image;
            BackColor = Palette.For(lightTheme).Background;
            if (IsHandleCreated)
            {
                // Windows 11 draws the rounded outline; match it to the theme.
                var border = ColorTranslator.ToWin32(Palette.For(lightTheme).Border);
                try { Native.DwmSetWindowAttribute(Handle, Native.DWMWA_BORDER_COLOR, ref border, sizeof(int)); }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
            }
            var screen = Screen.FromRectangle(anchor).Bounds;
            var x = Math.Max(screen.Left + 4, Math.Min(anchor.Left, screen.Right - image.Width - 4));
            Bounds = new Rectangle(x, anchor.Top - image.Height - (int)(8 * scale), image.Width, image.Height);
            Invalidate();
            if (!Visible) Show();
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
            if (disposing) _image?.Dispose();
            base.Dispose(disposing);
        }

        // Pure rendering so the card can be checked without a taskbar (see TASKBAR.md).
        internal static Bitmap Render(UsageSnapshot snapshot, bool offline, bool lightTheme, bool refreshing, ICollection<string> visibleIds, float scale, DateTime now)
        {
            scale = scale > 0 ? scale : 1;
            using (var card = new Card(Palette.For(lightTheme), scale, now))
            {
                int height;
                using (var probe = new Bitmap(1, 1))
                using (var graphics = Graphics.FromImage(probe))
                {
                    height = card.Paint(graphics, snapshot, offline, refreshing, visibleIds);
                }
                var bitmap = new Bitmap(card.Width, height, PixelFormat.Format32bppRgb);
                bitmap.SetResolution(96f, 96f);
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.Clear(card.Colors.Background);
                    card.Paint(graphics, snapshot, offline, refreshing, visibleIds);
                }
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
            private readonly float _scale;
            private readonly DateTime _now;
            private readonly Font _title, _body, _bodyBold, _small, _pill;
            private readonly float _padding;
            private Graphics _g;
            private float _y;

            public Card(Palette colors, float scale, DateTime now)
            {
                Colors = colors;
                _scale = scale;
                _now = now;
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

            public int Paint(Graphics graphics, UsageSnapshot snapshot, bool offline, bool refreshing, ICollection<string> visibleIds)
            {
                _g = graphics;
                _g.PageUnit = GraphicsUnit.Pixel;
                _g.SmoothingMode = SmoothingMode.AntiAlias;
                // The card is opaque, so ClearType can blend against the real background.
                _g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                _y = S(14);

                if (offline || snapshot == null)
                {
                    Header("Agent Usage", Colors.Muted, Colors.Muted, "꺼짐", BandRenderer.DangerColor);
                    _y += S(6);
                    Wrapped("모니터 서비스에 연결할 수 없습니다.", _body, Colors.Foreground);
                    Wrapped("우클릭 → '서비스 시작'으로 다시 켤 수 있습니다.", _small, Colors.Muted);
                }
                else
                {
                    var providers = BandRenderer.VisibleProviders(snapshot, visibleIds).ToList();
                    for (var index = 0; index < providers.Count; index++)
                    {
                        if (index > 0) Divider();
                        Provider(providers[index], refreshing);
                    }
                    if (providers.Count == 0) Wrapped("표시할 항목이 없습니다. 우클릭 메뉴에서 고르세요.", _body, Colors.Muted);
                }

                Divider();
                Text(refreshing ? "새로고침 중…" : "클릭  새로고침   ·   우클릭  메뉴", _small, Colors.Muted, Left, _y);
                _y += LineHeight(_small) + S(12);
                return (int)Math.Ceiling(_y);
            }

            private void Provider(ProviderInfo provider, bool refreshing)
            {
                var accent = BandRenderer.ProviderColor(provider, Colors.Foreground);
                string status = null;
                var statusColor = Colors.Muted;
                if (provider.LimitStatus == "needs-cli") { status = "로그인 필요"; statusColor = BandRenderer.WarnColor; }
                else if (provider.LimitStatus == "error") { status = "조회 실패"; statusColor = BandRenderer.DangerColor; }
                else if (provider.Active) { status = "사용 중"; statusColor = BandRenderer.ActiveColor; }
                else if (provider.HasUsage) { status = "대기"; }
                Header(provider.Label, accent, provider.Active ? BandRenderer.ActiveColor : accent, status, statusColor);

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
                foreach (var limit in provider.Limits)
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

            private void Header(string label, Color accent, Color dot, string status, Color statusColor)
            {
                var height = LineHeight(_title);
                var dotSize = S(8);
                using (var brush = new SolidBrush(dot))
                {
                    _g.FillEllipse(brush, Left, _y + (height - dotSize) / 2f, dotSize, dotSize);
                }
                Text(label, _title, accent, Left + dotSize + S(8), _y);
                if (!string.IsNullOrEmpty(status))
                {
                    var size = Measure(status, _pill);
                    var pillHeight = size.Height + S(4);
                    var pillWidth = size.Width + S(16);
                    var rect = new RectangleF(Right - pillWidth, _y + (height - pillHeight) / 2f, pillWidth, pillHeight);
                    using (var path = Rounded(rect, pillHeight / 2f))
                    using (var brush = new SolidBrush(Mix(Colors.Background, statusColor, Colors == Palette.For(true) ? 0.14 : 0.2)))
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
                Text(name, _body, dim ? Colors.Muted : Colors.Foreground, Left, _y + Baseline(_bodyBold) - Baseline(_body));
                var percent = Percent(limit.UsedPercent);
                Text(percent, _bodyBold, valueColor, Right - Measure(percent, _bodyBold).Width, _y);
                _y += LineHeight(_bodyBold) + S(3);

                var bar = new RectangleF(Left, _y, Right - Left, S(6));
                Bar(bar, limit.UsedPercent / 100.0, dim ? Colors.Muted : level, dim ? 0 : limit.RecentPercent / 100.0);
                var remaining = limit.ResetsAt.HasValue ? limit.ResetsAt.Value - _now : (TimeSpan?)null;
                if (remaining.HasValue && limit.WindowMinutes.HasValue && limit.WindowMinutes.Value > 0)
                {
                    // Even pace: where the fill would be if usage spread evenly over the window.
                    var elapsed = 1 - remaining.Value.TotalMinutes / limit.WindowMinutes.Value;
                    if (elapsed > 0.01 && elapsed < 0.99) PaceTick(bar, elapsed);
                }
                _y += bar.Height + S(4);

                if (remaining.HasValue || limit.Stale)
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
