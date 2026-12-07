using ComputerAlgebra;
using System.ComponentModel;
using System.Linq;

namespace Circuit
{
    /// <summary>
    /// Capacitor is a passive linear component with i = C*dV/dt.
    /// </summary>
    [Category("Generic")]
    [DisplayName("Capacitor")]
    [DefaultProperty("Capacitance")]
    [Description("Standard capacitor component")]
    public class Capacitor : TwoTerminal
    {
        private Quantity capacitance = new Quantity(100e-6m, Units.F);
        [Serialize, Description("Capacitance of this capacitor.")]
        public Quantity Capacitance { get { return capacitance; } set { if (capacitance.Set(value)) NotifyChanged(nameof(Capacitance)); } }

        public Capacitor() { Name = "C1"; }

        public static Expression Analyze(Analysis Mna, string Name, Node Anode, Node Cathode, Expression C)
        {
            Expression i;
            var loop = Mna.FindCapacitorPath(Anode.V, Cathode.V);
            if (loop != null)
            {
                // This capacitor closes a loop of capacitors: its voltage is the sum of the others'
                // around the loop, so it doesn't get a state variable of its own.
                i = C * loop.Aggregate((Expression)0, (sum, j) => sum + j.Sign * D(j.V, t));
            }
            else
            {
                // Ensure that V is not multiple variables.
                Expression V = Anode.V - Cathode.V;
                V = Mna.AddUnknownEqualTo("V" + Name, V);
                Mna.AddCapacitorBranch(Anode.V, Cathode.V, V);
                // i = C*dV/dt
                i = C * D(V, t);
            }
            //i = Mna.AddUnknownEqualTo("i" + Name, i);
            Mna.AddPassiveComponent(Anode, Cathode, i);
            return i;
        }
        public static Expression Analyze(Analysis Mna, Node Anode, Node Cathode, Expression C) { return Analyze(Mna, Mna.AnonymousName(), Anode, Cathode, C); }

        public override void Analyze(Analysis Mna) { Analyze(Mna, Name, Anode, Cathode, Capacitance); }

        protected internal override void LayoutSymbol(SymbolLayout Sym)
        {
            base.LayoutSymbol(Sym);

            Sym.AddWire(Anode, new Coord(0, 2));
            Sym.AddWire(Cathode, new Coord(0, -2));

            Sym.AddLine(EdgeType.Black, new Coord(-10, 2), new Coord(10, 2));
            Sym.AddLine(EdgeType.Black, new Coord(-10, -2), new Coord(10, -2));

            Sym.DrawText(() => Name, new Coord(12, 0), Alignment.Near, Alignment.Center);
            Sym.DrawText(() => capacitance.ToString(), new Coord(-12, 0), Alignment.Far, Alignment.Center);
        }
    }
}
