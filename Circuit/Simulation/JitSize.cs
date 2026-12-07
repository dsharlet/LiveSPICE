using System.Linq.Expressions;

namespace Circuit
{
    /// <summary>
    /// Estimates whether the .NET JIT will optimize a compiled lambda. The JIT compiles methods that are too large with
    /// "MinOpts" instead (no register allocation, no inlining), which is 2-3x slower for simulation code. In .NET 8, a
    /// method is too large with more than 60,000 bytes of IL, 2,000 basic blocks, 2,000 locals, or 8,000 local variable
    /// references. This estimates those from the expression tree, with some margin.
    /// </summary>
    internal sealed class JitSize : ExpressionVisitor
    {
        public int Nodes { get; private set; }
        public int Locals { get; private set; }
        public int LocalReferences { get; private set; }
        public int Branches { get; private set; }

        public static JitSize Of(LambdaExpression Lambda)
        {
            JitSize size = new JitSize();
            size.Visit(Lambda.Body);
            return size;
        }

        // Rough estimate of the IL size, in bytes: measured 2.6-3.0 bytes per node on the example circuits.
        public int ILBytes { get { return (int)(Nodes * 2.8); } }

        // Measured on the example circuits: the largest one the JIT optimized had about 34 KB of IL, 1300 locals and
        // 6400 local references in the expression tree; the smallest one it didn't had 59 KB of IL, or 1900 locals and
        // 11,000 local references (the JIT counts its own temporaries too, so its limits are reached sooner).
        public bool Optimizable
        {
            get { return ILBytes < 54000 && Branches < 1600 && Locals < 1600 && LocalReferences < 8000; }
        }

        public override Expression Visit(Expression node)
        {
            if (node != null)
                Nodes++;
            return base.Visit(node);
        }

        protected override Expression VisitBlock(BlockExpression node)
        {
            Locals += node.Variables.Count;
            return base.VisitBlock(node);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            LocalReferences++;
            return base.VisitParameter(node);
        }

        protected override Expression VisitConditional(ConditionalExpression node) { Branches += 2; return base.VisitConditional(node); }
        protected override Expression VisitGoto(GotoExpression node) { Branches++; return base.VisitGoto(node); }
        protected override Expression VisitLabel(LabelExpression node) { Branches++; return base.VisitLabel(node); }
        protected override Expression VisitLoop(LoopExpression node) { Branches += 2; return base.VisitLoop(node); }

        public override string ToString()
        {
            return string.Format("nodes {0} (~{1} bytes of IL), locals {2}, local references {3}, branches {4}, optimizable {5}",
                Nodes, ILBytes, Locals, LocalReferences, Branches, Optimizable);
        }
    }
}
