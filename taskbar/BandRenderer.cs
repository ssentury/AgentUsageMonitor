using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;

namespace AgentUsageTaskbar
{
    // Draws the two-line summary into a per-pixel-alpha bitmap. Text uses grayscale
    // antialiasing because ClearType cannot blend onto a transparent background.
    internal sealed class BandRenderer : IDisposable
    {
        internal static readonly Color ClaudeColor = Color.FromArgb(217, 119, 87);
        internal static readonly Color CodexColor = Color.FromArgb(87, 157, 255);
        internal static readonly Color AgyColor = Color.FromArgb(52, 168, 140);
        internal static readonly Color NormalColor = Color.FromArgb(74, 144, 226);
        internal static readonly Color ActiveColor = Color.FromArgb(63, 185, 80);
        internal static readonly Color WarnColor = Color.FromArgb(228, 163, 58);
        internal static readonly Color DangerColor = Color.FromArgb(229, 72, 77);

        private Font _font;
        private Font _boldFont;
        private float _fontScale;

        // spinnerFrame is set while a manual refresh is waiting for the service.
        // visibleIds picks the provider rows (in snapshot order); null shows every provider with usage.
        public Bitmap Render(UsageSnapshot snapshot, bool offline, bool lightTheme, float scale, int height, int? spinnerFrame = null, ICollection<string> visibleIds = null)
        {
            height = Math.Max(1, height);
            scale = scale > 0 ? scale : 1;
            var foreground = lightTheme ? Color.FromArgb(28, 28, 28) : Color.FromArgb(245, 245, 245);
            var muted = lightTheme ? Color.FromArgb(110, 110, 110) : Color.FromArgb(170, 170, 170);
            var rows = BuildRows(snapshot, offline, foreground, muted, spinnerFrame, visibleIds);
            EnsureFonts(scale);

            using (var measure = CreateBitmap(1, 1))
            using (var graphics = Graphics.FromImage(measure))
            {
                graphics.PageUnit = GraphicsUnit.Pixel;
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                // Measure the actual strings: fallback fonts for Korean can be taller than Segoe UI.
                var lineHeight = rows.SelectMany(row => row).Max(cell => MeasureSize(graphics, cell).Height);
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    var neededHeight = rows.Count * (lineHeight + 4f * scale);
                    if (neededHeight <= height - 4f) break;
                    scale *= Math.Max(1f, height - 4f) / neededHeight * 0.98f;
                    EnsureFonts(scale);
                    lineHeight = rows.SelectMany(row => row).Max(cell => MeasureSize(graphics, cell).Height);
                }
                // Columns align across rows so the numbers stay put while values change.
                var columnCount = rows.Max(row => row.Count);
                var widths = new float[columnCount];
                foreach (var row in rows)
                {
                    for (var index = 0; index < row.Count; index++)
                    {
                        widths[index] = Math.Max(widths[index], Measure(graphics, row[index]));
                    }
                }
                var gap = 8f * scale;
                var padding = 6f * scale;
                var width = (int)Math.Ceiling(padding * 2 + widths.Sum() + gap * Math.Max(0, columnCount - 1));

                var bitmap = CreateBitmap(Math.Max(width, 1), height);
                using (var canvas = Graphics.FromImage(bitmap))
                {
                    canvas.PageUnit = GraphicsUnit.Pixel;
                    // Alpha 1 keeps the whole band hit-testable without being visible.
                    canvas.Clear(Color.FromArgb(1, 0, 0, 0));
                    canvas.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    canvas.SmoothingMode = SmoothingMode.AntiAlias;
                    var barHeight = 3f * scale;
                    var barGap = 1f * scale;
                    var rowHeight = lineHeight + barGap + barHeight;
                    var top = Math.Max(0f, (height - rowHeight * rows.Count) / 2f);
                    var track = Color.FromArgb(lightTheme ? 40 : 60, muted);
                    for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
                    {
                        var x = padding;
                        var y = top + rowIndex * rowHeight;
                        for (var index = 0; index < rows[rowIndex].Count; index++)
                        {
                            var cell = rows[rowIndex][index];
                            if (cell.SpinnerFrame.HasValue)
                            {
                                DrawSpinner(canvas, x, y, widths[index], lineHeight, cell.SpinnerFrame.Value, cell.Color, scale);
                            }
                            else
                            {
                                using (var brush = new SolidBrush(cell.Color))
                                {
                                    canvas.DrawString(cell.Text, cell.Bold ? _boldFont : _font, brush, x, y, StringFormat.GenericTypographic);
                                }
                            }
                            if (cell.Fraction.HasValue)
                            {
                                DrawGauge(canvas, x, y + lineHeight + barGap, widths[index], barHeight, cell.Fraction.Value, cell.GaugeColor, track, cell.RecentFraction);
                            }
                            x += widths[index] + gap;
                        }
                    }
                }
                return bitmap;
            }
        }

        private static Bitmap CreateBitmap(int width, int height)
        {
            // Coordinates and pixel fonts already include the monitor scale; never scale them twice.
            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            bitmap.SetResolution(96f, 96f);
            return bitmap;
        }

        public static IEnumerable<ProviderInfo> VisibleProviders(UsageSnapshot snapshot, ICollection<string> visibleIds)
        {
            return snapshot.Providers.Where(item => visibleIds == null ? item.HasUsage : visibleIds.Contains(item.Id));
        }

        // Only two windows fit per row: the plan-wide 5h/7d ones, or the first reported ones
        // for providers that use other windows. The rest stay in the popup.
        public static List<LimitInfo> MainLimits(ProviderInfo provider)
        {
            // Always 5h before 7d: columns align by position across rows.
            var main = provider.Limits.Where(item => item.Window == "5h" || item.Window == "7d").OrderBy(item => item.Window == "5h" ? 0 : 1).ToList();
            return main.Count > 0 ? main : provider.Limits.Take(2).ToList();
        }

        private List<List<Cell>> BuildRows(UsageSnapshot snapshot, bool offline, Color foreground, Color muted, int? spinnerFrame, ICollection<string> visibleIds)
        {
            var rows = new List<List<Cell>>();
            if (offline || snapshot == null)
            {
                rows.Add(new List<Cell> { new Cell("Agent Usage", muted, true), new Cell("서비스 꺼짐", muted) });
                return rows;
            }
            foreach (var provider in VisibleProviders(snapshot, visibleIds))
            {
                var mainLimits = MainLimits(provider);
                var needsLogin = provider.LimitStatus == "needs-cli";
                var row = new List<Cell>
                {
                    // A yellow dot marks values that stopped updating because the CLI login expired.
                    spinnerFrame.HasValue
                        ? new Cell("●", NormalColor).WithSpinner(spinnerFrame.Value)
                        : new Cell("●", needsLogin ? WarnColor : provider.Active ? ActiveColor : muted),
                    new Cell(provider.Label, ProviderColor(provider, foreground), true),
                };
                if (needsLogin && mainLimits.Count == 0)
                {
                    row.Add(new Cell("CLI 로그인 필요", WarnColor));
                }
                else if (mainLimits.Count == 0)
                {
                    // Nothing reported yet, or the provider cannot be read; the popup explains why.
                    row.Add(new Cell(provider.LimitStatus == "error" ? "조회 실패" : "사용량 정보 없음", muted));
                }
                else
                {
                    foreach (var limit in mainLimits)
                    {
                        // While refreshing, the old values are dimmed until fresh ones arrive.
                        // The text stays neutral; only the gauge carries the usage level color.
                        var dimmed = limit.Stale || spinnerFrame.HasValue;
                        var gaugeColor = dimmed ? muted : LevelColor(limit.UsedPercent, NormalColor);
                        var text = limit.Window + " " + Math.Round(limit.UsedPercent).ToString(CultureInfo.InvariantCulture)
                            + "% ↻" + ResetCountdown(limit.ResetsAt, limit.Window == "7d" || (limit.ResetsAt.HasValue && (limit.ResetsAt.Value - DateTime.Now).TotalHours >= 24));
                        row.Add(new Cell(text, dimmed ? muted : foreground).WithGauge(limit.UsedPercent / 100.0,
                            gaugeColor,
                            limit.Stale ? 0 : limit.RecentPercent / 100.0));
                    }
                }
                rows.Add(row);
            }
            if (rows.Count == 0) rows.Add(new List<Cell> { new Cell("Agent Usage", muted, true), new Cell("표시 항목 없음", muted) });
            return rows;
        }

        internal static Color ProviderColor(ProviderInfo provider, Color fallback)
        {
            return provider.Id == "claude" ? ClaudeColor : provider.Id == "codex" ? CodexColor : provider.Id == "agy" ? AgyColor : fallback;
        }

        internal static Color LevelColor(double usedPercent, Color normal)
        {
            return usedPercent >= 90 ? DangerColor : usedPercent >= 70 ? WarnColor : normal;
        }

        private static void DrawSpinner(Graphics canvas, float x, float y, float width, float height, int frame, Color color, float scale)
        {
            var size = Math.Min(width, height) * 0.62f;
            var left = x + (width - size) / 2f;
            var top = y + (height - size) / 2f;
            using (var pen = new Pen(color, Math.Max(1.2f, 1.6f * scale)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                canvas.DrawArc(pen, left, top, size, size, frame * 45 % 360, 270);
            }
        }

        private static void DrawGauge(Graphics canvas, float x, float y, float width, float height, double fraction, Color fill, Color track, double recent)
        {
            using (var brush = new SolidBrush(track))
            {
                canvas.FillRectangle(brush, x, y, width, height);
            }
            var filled = (float)Math.Max(0, Math.Min(1, fraction)) * width;
            if (filled < 1f && fraction > 0) filled = 1f;
            if (filled <= 0) return;
            using (var brush = new SolidBrush(fill))
            {
                canvas.FillRectangle(brush, x, y, filled, height);
            }
            // Fighting-game "recent damage": the tail of the fill that the last 10 minutes added, drawn lighter.
            var recentWidth = Math.Min(filled, (float)Math.Max(0, recent) * width);
            if (recentWidth > 0)
            {
                recentWidth = Math.Max(recentWidth, Math.Min(filled, height * 2f));
                var light = Color.FromArgb(fill.A, (fill.R + 255 * 2) / 3, (fill.G + 255 * 2) / 3, (fill.B + 255 * 2) / 3);
                using (var brush = new SolidBrush(light))
                {
                    canvas.FillRectangle(brush, x + filled - recentWidth, y, recentWidth, height);
                }
            }
        }

        private static string ResetCountdown(DateTime? resetsAt, bool days)
        {
            if (!resetsAt.HasValue) return days ? "-d --h" : "--:--";
            var minutes = (int)Math.Ceiling(Math.Max(0, (resetsAt.Value - DateTime.Now).TotalMinutes));
            if (days)
            {
                return (minutes / 1440).ToString(CultureInfo.InvariantCulture) + "d "
                    + (minutes % 1440 / 60).ToString(CultureInfo.InvariantCulture) + "h";
            }
            return (minutes / 60).ToString("00", CultureInfo.InvariantCulture) + ":"
                + (minutes % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        public static string Money(double usd)
        {
            if (usd >= 100) return "$" + Math.Round(usd).ToString(CultureInfo.InvariantCulture);
            return "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);
        }

        private float Measure(Graphics graphics, Cell cell)
        {
            return MeasureSize(graphics, cell).Width;
        }

        private SizeF MeasureSize(Graphics graphics, Cell cell)
        {
            return graphics.MeasureString(cell.Text, cell.Bold ? _boldFont : _font, PointF.Empty, StringFormat.GenericTypographic);
        }

        private void EnsureFonts(float scale)
        {
            if (_font != null && Math.Abs(_fontScale - scale) < 0.01f) return;
            _font?.Dispose();
            _boldFont?.Dispose();
            _font = new Font("Segoe UI", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            _boldFont = new Font("Segoe UI Semibold", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            _fontScale = scale;
        }

        public void Dispose()
        {
            _font?.Dispose();
            _boldFont?.Dispose();
        }

        private struct Cell
        {
            public readonly string Text;
            public readonly Color Color;
            public readonly bool Bold;
            public double? Fraction;
            public Color GaugeColor;
            public double RecentFraction;
            public int? SpinnerFrame;

            public Cell(string text, Color color, bool bold = false)
            {
                Text = text;
                Color = color;
                Bold = bold;
                Fraction = null;
                GaugeColor = color;
                RecentFraction = 0;
                SpinnerFrame = null;
            }

            public Cell WithSpinner(int frame)
            {
                var copy = this;
                copy.SpinnerFrame = frame;
                return copy;
            }

            public Cell WithGauge(double fraction, Color color, double recentFraction = 0)
            {
                var copy = this;
                copy.RecentFraction = recentFraction;
                copy.Fraction = fraction;
                copy.GaugeColor = color;
                return copy;
            }
        }
    }
}
