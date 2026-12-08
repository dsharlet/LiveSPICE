using System;
using System.Collections.Generic;
using System.ComponentModel;
using ComputerAlgebra;

namespace Circuit
{
    public enum TriodeModel
    {
        ChildLangmuir,
        DempwolfZolzer,
        Koren,
    }

    /// <summary>
    /// Base class for a triode.
    /// </summary>
    [Category("Vacuum Tubes")]
    [DisplayName("Triode")]
    public class Triode : Component
    {
        protected TriodeModel model;
        [Serialize, Description("Model implementation to use")]
        public TriodeModel Model { get { return model; } set { model = value; NotifyChanged(nameof(Model)); } }

        private bool simulateCapacitances;

        [Serialize, Category("Dempwolf-Zolzer")]
        public bool SimulateCapacitances { get { return simulateCapacitances; } set { simulateCapacitances = value; NotifyChanged(nameof(SimulateCapacitances)); } }

        private double mu = 100.0;
        [Serialize, Description("Voltage gain.")]
        public double Mu { get { return mu; } set { mu = value; NotifyChanged(nameof(Mu)); } }

        protected double k_ = 1.73e-6;
        [Serialize, Description("Generalized perveance."), Category("Child-Langmuir")]
        public double K { get { return k_; } set { k_ = value; NotifyChanged(nameof(K)); } }

        private double ex = 1.4;
        [Serialize, Category("Koren")]
        public double Ex { get { return ex; } set { ex = value; NotifyChanged(nameof(Ex)); } }

        private double kg = 1060.0;
        [Serialize, Category("Koren")]
        public double Kg { get { return kg; } set { kg = value; NotifyChanged(nameof(Kg)); } }

        private double kp = 600.0;
        [Serialize, Category("Koren")]
        public double Kp { get { return kp; } set { kp = value; NotifyChanged(nameof(Kp)); } }

        private double kvb = 300;
        [Serialize, Category("Koren")]
        public double Kvb { get { return kvb; } set { kvb = value; NotifyChanged(nameof(Kvb)); } }

        private Quantity rgk = new Quantity(1e6, Units.Ohm);
        [Serialize, Category("Koren")]
        public Quantity Rgk { get { return rgk; } set { if (rgk.Set(value)) NotifyChanged(nameof(Rgk)); } }

        private Quantity kn = new Quantity(.5, Units.V);
        [Serialize, Category("Koren"), Description("Knee size")]
        public Quantity Kn { get { return kn; } set { if (kn.Set(value)) NotifyChanged(nameof(Kn)); } }

        private Quantity vg = new Quantity(0.33, Units.V);
        [Serialize, Category("Koren")]
        public Quantity Vg { get { return vg; } set { if (vg.Set(value)) NotifyChanged(nameof(Vg)); } }

        private double gamma = 1.26;
        [Serialize, Category("Dempwolf-Zolzer")]
        public double Gamma { get { return gamma; } set { gamma = value; NotifyChanged(nameof(Gamma)); } }

        private double _g = 2.242E-3;
        [Serialize, Category("Dempwolf-Zolzer")]
        public double G { get { return _g; } set { _g = value; NotifyChanged(nameof(G)); } }

        private double gg = 6.177E-4;
        [Serialize, Category("Dempwolf-Zolzer")]
        public double Gg { get { return gg; } set { gg = value; NotifyChanged(nameof(Gg)); } }

        private double c = 3.4;
        [Serialize, Category("Dempwolf-Zolzer")]
        public double C { get { return c; } set { c = value; NotifyChanged(nameof(C)); } }

        private double cg = 9.901;
        [Serialize, Category("Dempwolf-Zolzer")]
        public double Cg { get { return cg; } set { cg = value; NotifyChanged(nameof(Cg)); } }

        private double xi = 1.314;
        [Serialize, Category("Dempwolf-Zolzer")]
        public double Xi { get { return xi; } set { xi = value; NotifyChanged(nameof(Xi)); } }

        private Quantity ig0 = new Quantity(8.025E-8, Units.A);
        [Serialize, Category("Dempwolf-Zolzer")]
        public Quantity Ig0 { get { return ig0; } set { ig0 = value; NotifyChanged(nameof(Ig0)); } }

        private Quantity _cgp = new Quantity(2.4e-12m, Units.F);
        [Serialize, Description("Grid to plate capacitance.")]
        public Quantity Cgp { get { return _cgp; } set { _cgp = value; NotifyChanged(nameof(Cgp)); } }

        private Quantity _cgk = new Quantity(2.3e-12m, Units.F);
        [Serialize, Description("Grid to cathode capacitance.")]
        public Quantity Cgk { get { return _cgk; } set { _cgk = value; NotifyChanged(nameof(Cgk)); } }

        private Quantity _cpk = new Quantity(9e-13m, Units.F);
        [Serialize, Description("Plate to cathode capacitance.")]
        public Quantity Cpk { get { return _cpk; } set { _cpk = value; NotifyChanged(nameof(Cpk)); } }


        private Terminal p, g, k;
        public override IEnumerable<Terminal> Terminals
        {
            get
            {
                yield return p;
                yield return g;
                yield return k;
            }
        }
        [Browsable(false)]
        public Terminal Plate { get { return p; } }
        [Browsable(false)]
        public Terminal Grid { get { return g; } }
        [Browsable(false)]
        public Terminal Cathode { get { return k; } }

        public Triode()
        {
            p = new Terminal(this, "P");
            g = new Terminal(this, "G");
            k = new Terminal(this, "K");
            Name = "V1";
        }

        public override void Analyze(Analysis Mna)
        {
            Expression Vpk = p.V - k.V;
            Expression Vgk = g.V - k.V;

            Expression ip, ig, ik;
            switch (model)
            {
                case TriodeModel.ChildLangmuir:
                    Expression Ed = Mu * Vgk + Vpk;
                    ip = Call.If(Ed > 0, K * Binary.Power(Ed, 1.5), 0);
                    ig = 0;
                    ik = -(ip + ig);
                    break;
                case TriodeModel.Koren:
                    Expression w = Kp * (1.0 / Mu + Vgk * Binary.Power(Kvb + Vpk * Vpk, -0.5));
                    var spFn = GetKorenSoftplusPowLut(Ex);
                    ip = Mna.AddUnknownEqualTo(Call.If(Vpk > 0, (2d / Kg) * Binary.Power(Vpk / Kp, Ex) * Call.New(spFn, w), 0));

                    var vg = (Real)Vg;
                    var knee = (Real)Kn;
                    var rg1 = (Real)Rgk;

                    var a = 1 / (4 * knee * rg1);
                    var b = (knee - vg) / (2 * knee * rg1);
                    var c = (-a * Binary.Power(vg - knee, 2)) - (b * (vg - knee));

                    ig = Mna.AddUnknownEqualTo(Call.If(Vgk < vg - knee, 0, Call.If(Vgk > vg + knee, (Vgk - vg) / rg1, a * Vgk * Vgk + b * Vgk + c)));
                    ik = -(ip + ig);
                    break;
                case TriodeModel.DempwolfZolzer:
                    var igFn = GetDempwolfGridLut(Gg, Cg, Xi, (double)Ig0);
                    var ikFn = GetDempwolfCathodeLut(G, C, Gamma);
                    ig = Call.New(igFn, Vgk);
                    ik = Call.New(ikFn, (Vpk / Mu) + Vgk);
                    ip = -(ik + ig);
                    break;
                default:
                    throw new NotImplementedException("Triode model " + model.ToString());
            }

            if (SimulateCapacitances)
            {
                Capacitor.Analyze(Mna, Name + "_cgp", p, g, _cgp);
                Capacitor.Analyze(Mna, Name + "_cgk", g, k, _cgk);
                Capacitor.Analyze(Mna, Name + "_cpk", p, k, _cpk);
            }

            Mna.AddTerminal(p, ip);
            Mna.AddTerminal(g, ig);
            Mna.AddTerminal(k, ik);
        }

        protected internal override void LayoutSymbol(SymbolLayout Sym)
        {
            Sym.AddTerminal(p, new Coord(0, 20), new Coord(0, 5));
            Sym.AddWire(new Coord(-10, 5), new Coord(10, 5));

            Sym.AddTerminal(g, new Coord(-20, 0), new Coord(-12, 0));
            for (int i = -10; i < 10; i += 8)
                Sym.AddWire(new Coord(i, 0), new Coord(i + 4, 0));

            Sym.AddTerminal(k, new Coord(-10, -20), new Coord(-10, -7), new Coord(-8, -5), new Coord(8, -5), new Coord(10, -7));

            Sym.AddCircle(EdgeType.Black, new Coord(0, 0), 20);

            if (PartNumber != null)
                Sym.DrawText(() => PartNumber, new Coord(-2, 20), Alignment.Far, Alignment.Near);
            Sym.DrawText(() => Name, new Point(-8, -20), Alignment.Near, Alignment.Far);
        }


        // ln(1+e^x) = x for large x, and large x causes numerical issues.
        private static Expression Ln1Exp(Expression x)
        {
            return Call.If(x > 50, x, Call.Ln(1 + Call.Exp(x)));
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, WeakReference<HermiteLutFunction>> lutCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, WeakReference<HermiteLutFunction>>();

        internal static HermiteLutFunction GetOrBuildLut(string key, Func<HermiteLutFunction> factory)
        {
            if (lutCache.TryGetValue(key, out var weak) && weak.TryGetTarget(out var existing))
                return existing;

            var created = factory();
            lutCache[key] = new WeakReference<HermiteLutFunction>(created);

            if (lutCache.Count > 64)
            {
                foreach (var kv in lutCache)
                {
                    if (!kv.Value.TryGetTarget(out _))
                        lutCache.TryRemove(kv.Key, out _);
                }
            }
            return created;
        }

        internal static double Softplus(double x) => x > 50.0 ? x : (x < -50.0 ? 0.0 : Math.Log(1.0 + Math.Exp(x)));
        internal static double Sigmoid(double x) => x > 50.0 ? 1.0 : (x < -50.0 ? 0.0 : 1.0 / (1.0 + Math.Exp(-x)));

        internal static HermiteLutFunction GetKorenSoftplusPowLut(double ex)
        {
            string key = FormattableString.Invariant($"koren_sp_{ex:R}");
            return GetOrBuildLut(key, () =>
            {
                Func<double, double> val = w =>
                {
                    if (w <= -50.0) return 0.0;
                    return Math.Pow(Softplus(w), ex);
                };
                Func<double, double> deriv = w =>
                {
                    if (w <= -50.0) return 0.0;
                    return ex * Math.Pow(Softplus(w), ex - 1.0) * Sigmoid(w);
                };
                return HermiteLutFunction.New(key, new CubicHermiteLut(-50.0, 150.0, 2048, val, deriv, 0.0, 0.0));
            });
        }

        /// <summary>
        /// Get the lookup table function with the given name (as made by the functions here, or Component's LinExpm1,
        /// or the derivative of one, with "_d" appended), building it if necessary. Used to recreate the functions of a
        /// solution in another process (see SolutionSerializer). Returns null if the name isn't one of these.
        /// </summary>
        internal static HermiteLutFunction ResolveLut(string Name)
        {
            bool deriv = Name.EndsWith("_d");
            string key = deriv ? Name.Substring(0, Name.Length - 2) : Name;
            HermiteLutFunction f = null;
            string[] parts = key.Split('_');
            double P(int i) { return double.Parse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture); }
            if (key == "LinExpm1")
                f = Component.LinExpm1Function;
            else if (key.StartsWith("koren_sp_") && parts.Length == 3)
                f = GetKorenSoftplusPowLut(P(2));
            else if (key.StartsWith("dz_ig_") && parts.Length == 6)
                f = GetDempwolfGridLut(P(2), P(3), P(4), P(5));
            else if (key.StartsWith("dz_ik_") && parts.Length == 5)
                f = GetDempwolfCathodeLut(P(2), P(3), P(4));
            if (f == null || f.Name != key)
                return null;
            return deriv ? f.Derivative : f;
        }

        private static HermiteLutFunction GetDempwolfGridLut(double gg, double cg, double xi, double ig0)
        {
            string key = FormattableString.Invariant($"dz_ig_{gg:R}_{cg:R}_{xi:R}_{ig0:R}");
            return GetOrBuildLut(key, () =>
            {
                double xMin = -50.0 / cg;
                double xMax = 20.0;
                Func<double, double> val = v =>
                {
                    double ex = cg * v;
                    if (ex <= -50.0) return ig0;
                    return gg * Math.Pow(Softplus(ex) / cg, xi) + ig0;
                };
                Func<double, double> deriv = v =>
                {
                    double ex = cg * v;
                    if (ex <= -50.0) return 0.0;
                    double sp = Softplus(ex) / cg;
                    return gg * xi * Math.Pow(sp, xi - 1.0) * Sigmoid(ex);
                };
                return HermiteLutFunction.New(key, new CubicHermiteLut(xMin, xMax, 2048, val, deriv, ig0, 0.0));
            });
        }

        private static HermiteLutFunction GetDempwolfCathodeLut(double g, double c, double gamma)
        {
            string key = FormattableString.Invariant($"dz_ik_{g:R}_{c:R}_{gamma:R}");
            return GetOrBuildLut(key, () =>
            {
                double xMin = -50.0 / c;
                double xMax = 40.0;
                Func<double, double> val = z =>
                {
                    double ex = c * z;
                    if (ex <= -50.0) return 0.0;
                    return -g * Math.Pow(Softplus(ex) / c, gamma);
                };
                Func<double, double> deriv = z =>
                {
                    double ex = c * z;
                    if (ex <= -50.0) return 0.0;
                    double sp = Softplus(ex) / c;
                    return -g * gamma * Math.Pow(sp, gamma - 1.0) * Sigmoid(ex);
                };
                return HermiteLutFunction.New(key, new CubicHermiteLut(xMin, xMax, 2048, val, deriv, 0.0, 0.0));
            });
        }
    }

    // Deprecated triode classes.
    [Obsolete]
    public class KorenTriode : Triode
    {
        public KorenTriode() { model = TriodeModel.Koren; }
    }

    [Obsolete]
    public class ChildLangmuirTriode : Triode
    {
        public ChildLangmuirTriode() { model = TriodeModel.ChildLangmuir; }
    }
}
