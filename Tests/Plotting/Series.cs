using System;
using System.Collections.Generic;
using System.Linq;

namespace Plotting
{
    /// <summary>
    /// A point in plot coordinates.
    /// </summary>
    public struct Point
    {
        public double X, Y;
        public Point(double X, double Y) { this.X = X; this.Y = Y; }
    }

    /// <summary>
    /// A data series.
    /// </summary>
    public abstract class Series
    {
        private string name = "y[x]";
        public string Name { get { return name; } set { name = value; } }

        /// <summary>
        /// SVG color of this series. If null, the collection assigns one.
        /// </summary>
        public string Color { get; set; }

        /// <summary>
        /// Evaluate the series in the range [x0, x1]. Each array is one connected run of points.
        /// </summary>
        public abstract List<Point[]> Evaluate(double x0, double x1);

        protected static double Clamp(double x)
        {
            if (x > 1e6)
                return 1e6;
            else if (x < -1e6)
                return -1e6;
            else
                return x;
        }
    }

    /// <summary>
    /// Data series derived from a lambda function.
    /// </summary>
    public class Function : Series
    {
        protected Func<double, double> f;
        public Function(Func<double, double> f) { this.f = f; }

        public override List<Point[]> Evaluate(double x0, double x1)
        {
            int N = 2048;

            List<Point[]> points = new List<Point[]>();

            List<Point> run = new List<Point>();
            for (int i = 0; i <= N; ++i)
            {
                double x = ((x1 - x0) * i) / N + x0;
                double fx = Clamp(f(x));

                if (double.IsNaN(fx) || double.IsInfinity(fx))
                {
                    if (run.Count > 1)
                        points.Add(run.ToArray());
                    run.Clear();
                }
                else
                {
                    run.Add(new Point(x, fx));
                }
            }
            if (run.Count > 1)
                points.Add(run.ToArray());

            return points;
        }
    }

    /// <summary>
    /// Explicit point list.
    /// </summary>
    public class Scatter : Series
    {
        protected Point[] points;
        public Scatter(KeyValuePair<double, double>[] Points)
        {
            points = Points.Select(i => new Point(i.Key, Clamp(i.Value))).ToArray();
        }

        public override List<Point[]> Evaluate(double x0, double x1)
        {
            return new List<Point[]>() { points.ToArray() };
        }
    }
}
