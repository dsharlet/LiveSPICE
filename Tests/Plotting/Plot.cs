using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Plotting
{
    /// <summary>
    /// A single plot, rendered to an SVG file. This has no platform dependencies, so the
    /// tests can produce plots on any OS.
    /// </summary>
    public class Plot
    {
        protected SeriesCollection series = new SeriesCollection();
        /// <summary>
        /// The series displayed in this plot.
        /// </summary>
        public SeriesCollection Series { get { return series; } }

        /// <summary>
        /// Size of the plot image.
        /// </summary>
        public int Width { get; set; } = 300;
        public int Height { get; set; } = 300;

        /// <summary>
        /// Plot area bounds. If y0 or y1 is NaN, the y bounds are computed from the data.
        /// </summary>
        public double x0 { get; set; } = -10.0;
        public double y0 { get; set; } = double.NaN;
        public double x1 { get; set; } = 10.0;
        public double y1 { get; set; } = double.NaN;

        /// <summary>
        /// Axis labels.
        /// </summary>
        public string xLabel { get; set; }
        public string yLabel { get; set; }

        /// <summary>
        /// Title of the plot.
        /// </summary>
        public string Title { get; set; }

        /// <summary>
        /// Show or hide the legend.
        /// </summary>
        public bool ShowLegend { get; set; } = true;

        private const double FontSize = 12.0;
        // Rough average glyph width for a sans-serif font, used to lay out text without measuring it.
        private static double TextWidth(string s, double size) { return (s ?? "").Length * size * 0.55; }

        private static string F(double x) { return x.ToString("0.##", CultureInfo.InvariantCulture); }
        private static string Escape(string s)
        {
            return (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        /// <summary>
        /// Write the plot to an SVG file. If the file name has a different extension, it is replaced with .svg.
        /// </summary>
        public void Save(string Filename)
        {
            if (!string.Equals(Path.GetExtension(Filename), ".svg", StringComparison.OrdinalIgnoreCase))
                Filename = Path.ChangeExtension(Filename, ".svg");
            File.WriteAllText(Filename, ToSvg());
        }

        /// <summary>
        /// Render the plot to an SVG document.
        /// </summary>
        public string ToSvg()
        {
            StringBuilder svg = new StringBuilder();
            svg.AppendFormat(CultureInfo.InvariantCulture,
                "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{0}\" height=\"{1}\" viewBox=\"0 0 {0} {1}\" font-family=\"sans-serif\" font-size=\"{2}\">\n",
                Width, Height, F(FontSize));
            svg.AppendFormat("<rect width=\"{0}\" height=\"{1}\" fill=\"white\"/>\n", Width, Height);

            // Plot area, shrunk by the title, labels and legend.
            double left = 10, top = 10, right = Width - 10, bottom = Height - 10;

            if (Title != null)
            {
                double size = FontSize * 1.5;
                svg.AppendFormat("<text x=\"{0}\" y=\"{1}\" font-size=\"{2}\" font-weight=\"bold\" text-anchor=\"middle\">{3}</text>\n",
                    F((left + right) / 2), F(top + size), F(size), Escape(Title));
                top += size + 10;
            }

            double labelSize = FontSize * 1.25;
            if (xLabel != null)
            {
                svg.AppendFormat("<text x=\"{0}\" y=\"{1}\" font-size=\"{2}\" text-anchor=\"middle\">{3}</text>\n",
                    F((left + right) / 2), F(bottom - 5), F(labelSize), Escape(xLabel));
                bottom -= labelSize + 10;
            }
            if (yLabel != null)
            {
                double cx = left + labelSize, cy = (top + bottom) / 2;
                svg.AppendFormat("<text x=\"{0}\" y=\"{1}\" font-size=\"{2}\" text-anchor=\"middle\" transform=\"rotate(-90 {0} {1})\">{3}</text>\n",
                    F(cx), F(cy), F(labelSize), Escape(yLabel));
                left += labelSize + 10;
            }
            // Room for the tick labels.
            left += 40;
            bottom -= 20;

            List<Series> all = series.ToList();
            if (ShowLegend && all.Count > 0)
            {
                double legendWidth = all.Max(i => TextWidth(i.Name, FontSize));
                double y = top;
                foreach (Series i in all)
                {
                    double lx = right - legendWidth;
                    svg.AppendFormat("<line x1=\"{0}\" y1=\"{2}\" x2=\"{1}\" y2=\"{2}\" stroke=\"{3}\"/>\n",
                        F(lx - 25), F(lx - 5), F(y + FontSize / 2), i.Color);
                    svg.AppendFormat("<text x=\"{0}\" y=\"{1}\">{2}</text>\n", F(lx), F(y + FontSize), Escape(i.Name));
                    y += FontSize * 1.3;
                }
                right -= legendWidth + 30;
            }

            svg.AppendFormat("<rect x=\"{0}\" y=\"{1}\" width=\"{2}\" height=\"{3}\" fill=\"white\" stroke=\"gray\"/>\n",
                F(left), F(top), F(right - left), F(bottom - top));

            if (all.Count > 0)
            {
                double py0 = y0, py1 = y1;
                if (double.IsNaN(py0) || double.IsNaN(py1))
                    series.AutoBounds(x0, x1, out py0, out py1);
                double px0 = x0, px1 = x1;
                if (px1 == px0) px1 = px0 + 1;
                if (py1 == py0) py1 = py0 + 1;

                double Tx(double x) { return left + (x - px0) / (px1 - px0) * (right - left); }
                double Ty(double y) { return bottom - (y - py0) / (py1 - py0) * (bottom - top); }

                // Grid and tick labels.
                double dx = Partition((px1 - px0) / Math.Max(1, Width / 80));
                for (double x = px0 - px0 % dx; x <= px1; x += dx)
                {
                    if (x < px0) continue;
                    double tx = Tx(x);
                    svg.AppendFormat("<line x1=\"{0}\" y1=\"{1}\" x2=\"{0}\" y2=\"{2}\" stroke=\"lightgray\"/>\n", F(tx), F(top), F(bottom));
                    svg.AppendFormat("<text x=\"{0}\" y=\"{1}\" text-anchor=\"middle\">{2}</text>\n",
                        F(tx), F(bottom + FontSize + 3), x.ToString("G3", CultureInfo.InvariantCulture));
                }
                double dy = Partition((py1 - py0) / Math.Max(1, Height / 50));
                for (double y = py0 - py0 % dy; y <= py1; y += dy)
                {
                    if (y < py0) continue;
                    double ty = Ty(y);
                    svg.AppendFormat("<line x1=\"{0}\" y1=\"{2}\" x2=\"{1}\" y2=\"{2}\" stroke=\"lightgray\"/>\n", F(left), F(right), F(ty));
                    svg.AppendFormat("<text x=\"{0}\" y=\"{1}\" text-anchor=\"end\">{2}</text>\n",
                        F(left - 3), F(ty + FontSize / 3), y.ToString("G3", CultureInfo.InvariantCulture));
                }

                // Axes.
                if (py0 <= 0 && 0 <= py1)
                    svg.AppendFormat("<line x1=\"{0}\" y1=\"{2}\" x2=\"{1}\" y2=\"{2}\" stroke=\"black\"/>\n", F(left), F(right), F(Ty(0)));
                if (px0 <= 0 && 0 <= px1)
                    svg.AppendFormat("<line x1=\"{0}\" y1=\"{1}\" x2=\"{0}\" y2=\"{2}\" stroke=\"black\"/>\n", F(Tx(0)), F(top), F(bottom));

                // Series, clipped to the plot area.
                svg.AppendFormat("<clipPath id=\"area\"><rect x=\"{0}\" y=\"{1}\" width=\"{2}\" height=\"{3}\"/></clipPath>\n",
                    F(left), F(top), F(right - left), F(bottom - top));
                svg.Append("<g clip-path=\"url(#area)\" fill=\"none\" stroke-width=\"0.5\">\n");
                foreach (Series i in all)
                {
                    foreach (Point[] run in i.Evaluate(px0, px1))
                    {
                        if (run.Length < 2)
                            continue;
                        svg.AppendFormat("<polyline stroke=\"{0}\" points=\"", i.Color);
                        foreach (Point p in run)
                            svg.Append(F(Tx(p.X))).Append(',').Append(F(Ty(p.Y))).Append(' ');
                        svg.Append("\"/>\n");
                    }
                }
                svg.Append("</g>\n");
            }

            svg.Append("</svg>\n");
            return svg.ToString();
        }

        private static double Partition(double P)
        {
            double[] Partitions = { 10.0, 4.0, 2.0 };

            double p = Math.Pow(10.0, Math.Ceiling(Math.Log10(P)));
            foreach (double i in Partitions)
                if (p / i > P)
                    return p / i;
            return p;
        }
    }
}
