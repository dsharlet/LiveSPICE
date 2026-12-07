using ComputerAlgebra;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

namespace Circuit
{
    /// <summary>
    /// Binary serialization of expressions and TransientSolutions, used to move solutions between processes (see
    /// SolverProcess). The serialization is exact: constants are stored as exact rationals, and each shared
    /// subexpression is stored once.
    ///
    /// Only the kinds of expressions that appear in circuit solutions are supported. Serialize throws
    /// NotSupportedException for anything else, so the caller can solve the circuit some other way.
    /// </summary>
    public static class SolutionSerializer
    {
        private const int Magic = 0x5350534C; // "LSPS"
        private const int Version = 1;

        // Parse an exact rational written by Real.ToString.
        internal static Real ParseReal(string s)
        {
            int slash = s.IndexOf('/');
            if (slash < 0)
                return new Real(BigInteger.Parse(s));
            BigInteger n = BigInteger.Parse(s.Substring(0, slash));
            BigInteger d = BigInteger.Parse(s.Substring(slash + 1));
            return new Real(BigRational.Unchecked(n, d));
        }

        private enum Tag : byte
        {
            End = 0,
            // Functions.
            UnknownFunction,
            GlobalFunction,
            LookupTableFunction,
            // Expressions.
            Constant,
            Variable,
            Call,
            Add,
            Multiply,
            Power,
            Binary,
            Unary,
            Arrow,
            Equal,
            LinearCombination,
        }

        private enum SetKind : byte
        {
            LinearSolutions = 1,
            NewtonIteration,
        }

        /// <summary>
        /// Serialize a solution, including the expressions passed in Extra (such as the inputs and outputs of a
        /// simulation), which are returned by Deserialize.
        /// </summary>
        public static byte[] Serialize(TransientSolution Solution)
        {
            Writer w = new Writer();
            BinaryWriter root = w.Root;

            root.Write(w.Ref(Solution.TimeStep));
            w.WriteRefs(Solution.InitialConditions);
            List<SolutionSet> sets = Solution.Solutions.ToList();
            root.Write(sets.Count);
            foreach (SolutionSet i in sets)
            {
                switch (i)
                {
                    case LinearSolutions S:
                        root.Write((byte)SetKind.LinearSolutions);
                        w.WriteRefs(S.Solutions);
                        break;
                    case NewtonIteration S:
                        root.Write((byte)SetKind.NewtonIteration);
                        root.Write(S.KnownDeltas != null);
                        if (S.KnownDeltas != null)
                            w.WriteRefs(S.KnownDeltas);
                        w.WriteRefs(S.Equations);
                        w.WriteRefs(S.UnknownDeltas);
                        w.WriteRefs(S.Guesses);
                        break;
                    default:
                        throw new NotSupportedException("Can't serialize solution set " + i.GetType().Name);
                }
            }
            return w.ToArray();
        }

        public static TransientSolution Deserialize(byte[] Data)
        {
            Reader r = new Reader(Data);
            BinaryReader root = r.Root;

            Expression h = r.Get(root.ReadInt32());
            List<Arrow> initialConditions = r.ReadRefs<Arrow>();
            int count = root.ReadInt32();
            List<SolutionSet> sets = new List<SolutionSet>(count);
            for (int i = 0; i < count; ++i)
            {
                SetKind kind = (SetKind)root.ReadByte();
                switch (kind)
                {
                    case SetKind.LinearSolutions:
                        sets.Add(new LinearSolutions(r.ReadRefs<Arrow>()));
                        break;
                    case SetKind.NewtonIteration:
                        List<Arrow> known = root.ReadBoolean() ? r.ReadRefs<Arrow>() : null;
                        List<LinearCombination> equations = r.ReadRefs<LinearCombination>();
                        List<Expression> unknowns = r.ReadRefs<Expression>();
                        List<Arrow> guesses = r.ReadRefs<Arrow>();
                        sets.Add(known != null
                            ? new NewtonIteration(known, equations, unknowns, guesses)
                            : new NewtonIteration(equations, unknowns, guesses));
                        break;
                    default:
                        throw new InvalidDataException("Unknown solution set kind " + kind);
                }
            }
            return new TransientSolution(h, sets, initialConditions);
        }

        /// <summary>
        /// Serialize, deserialize, and check the result is equal to the solution, to verify that the serialization of a
        /// solution is exact. Throws NotSupportedException if it isn't.
        /// </summary>
        public static byte[] SerializeVerified(TransientSolution Solution)
        {
            byte[] data = Serialize(Solution);
            TransientSolution copy = Deserialize(data);

            bool Same<T>(IEnumerable<T> a, IEnumerable<T> b) where T : Expression
            {
                return a.Count() == b.Count() && a.Zip(b, (x, y) => x.Equals(y)).All(i => i);
            }
            bool equal = Solution.TimeStep.Equals(copy.TimeStep) &&
                Same(Solution.InitialConditions, copy.InitialConditions) &&
                Solution.Solutions.Count() == copy.Solutions.Count() &&
                Solution.Solutions.Zip(copy.Solutions, (a, b) =>
                {
                    if (a is LinearSolutions la && b is LinearSolutions lb)
                        return Same(la.Solutions, lb.Solutions);
                    if (a is NewtonIteration na && b is NewtonIteration nb)
                        return (na.KnownDeltas == null) == (nb.KnownDeltas == null) &&
                            (na.KnownDeltas == null || Same(na.KnownDeltas, nb.KnownDeltas)) &&
                            na.Equations.Count() == nb.Equations.Count() &&
                            na.Equations.Zip(nb.Equations, (x, y) => SameLinearCombination(x, y)).All(i => i) &&
                            Same(na.UnknownDeltas, nb.UnknownDeltas) &&
                            Same(na.Guesses, nb.Guesses);
                    return false;
                }).All(i => i);
            if (!equal)
                throw new NotSupportedException("The serialized solution is not equal to the solution.");
            return data;
        }

        private static bool SameLinearCombination(LinearCombination a, LinearCombination b)
        {
            var ta = a.ToList();
            var tb = b.ToList();
            return ta.Count == tb.Count && ta.Zip(tb, (x, y) => x.Key.Equals(y.Key) && x.Value.Equals(y.Value)).All(i => i);
        }

        private sealed class Writer
        {
            private readonly MemoryStream records = new MemoryStream();
            private readonly BinaryWriter w;
            private readonly MemoryStream rootStream = new MemoryStream();
            public readonly BinaryWriter Root;

            private readonly Dictionary<object, int> ids = new Dictionary<object, int>(new IdentityComparer());
            private int next = 0;

            public Writer()
            {
                w = new BinaryWriter(records, Encoding.UTF8, true);
                Root = new BinaryWriter(rootStream, Encoding.UTF8, true);
            }

            public void WriteRefs<T>(IEnumerable<T> Items) where T : Expression
            {
                List<int> refs = Items.Select(i => Ref(i)).ToList();
                Root.Write(refs.Count);
                foreach (int i in refs)
                    Root.Write(i);
            }

            private int Define(object x, Tag tag)
            {
                w.Write((byte)tag);
                int id = next++;
                ids[x] = id;
                return id;
            }

            private int[] Refs(IEnumerable<Expression> x) { return x.Select(i => Ref(i)).ToArray(); }
            private void Write(int[] refs)
            {
                w.Write(refs.Length);
                foreach (int i in refs)
                    w.Write(i);
            }

            private int FunctionRef(Function f, IEnumerable<Expression> Args)
            {
                if (ids.TryGetValue(f, out int id))
                    return id;

                if (f is UnknownFunction)
                {
                    List<Variable> parameters = f.Parameters.ToList();
                    if (parameters.Any(i => i.GetType() != typeof(Variable)))
                        throw new NotSupportedException("Can't serialize function " + f.Name);
                    id = Define(f, Tag.UnknownFunction);
                    w.Write(f.Name);
                    w.Write(parameters.Count);
                    foreach (Variable i in parameters)
                        w.Write(i.Name);
                    return id;
                }

                // Lookup table functions of the components are recreated from their names.
                if (f is HermiteLutFunction lut)
                {
                    HermiteLutFunction table = Triode.ResolveLut(lut.Name);
                    if (table == null || table.IsDeriv != lut.IsDeriv)
                        throw new NotSupportedException("Can't serialize function " + f.Name);
                    id = Define(f, Tag.LookupTableFunction);
                    w.Write(f.Name);
                    return id;
                }

                // Other functions must be found by name in the global namespace.
                Function resolved;
                try
                {
                    resolved = Namespace.Global.Resolve(f.Name, Args);
                }
                catch (Exception)
                {
                    resolved = null;
                }
                if (resolved == null || !ReferenceEquals(resolved, f) && !(resolved.GetType() == f.GetType() && resolved.Equals(f)))
                    throw new NotSupportedException("Can't serialize function " + f.Name);
                id = Define(f, Tag.GlobalFunction);
                w.Write(f.Name);
                return id;
            }

            public int Ref(Expression x)
            {
                if (ids.TryGetValue(x, out int id))
                    return id;

                switch (x)
                {
                    case Constant c:
                        id = Define(x, Tag.Constant);
                        w.Write(c.Value.ToString());
                        return id;
                    case Variable v:
                        if (v.GetType() != typeof(Variable) || !ReferenceEquals(v.Ring, Reals.New()))
                            throw new NotSupportedException("Can't serialize variable " + v.Name);
                        id = Define(x, Tag.Variable);
                        w.Write(v.Name);
                        return id;
                    case Call c:
                    {
                        List<Expression> args = c.Arguments.ToList();
                        int[] refs = Refs(args);
                        int f = FunctionRef(c.Target, args);
                        id = Define(x, Tag.Call);
                        w.Write(f);
                        Write(refs);
                        return id;
                    }
                    case LinearCombination lc:
                    {
                        var terms = lc.Select(i => (Ref(i.Key), Ref(i.Value))).ToList();
                        id = Define(x, Tag.LinearCombination);
                        w.Write(terms.Count);
                        foreach (var (k, v) in terms)
                        {
                            w.Write(k);
                            w.Write(v);
                        }
                        return id;
                    }
                    case Sum s when s.GetType().Name == "Add":
                    {
                        int[] refs = Refs(s.Terms);
                        id = Define(x, Tag.Add);
                        Write(refs);
                        return id;
                    }
                    case Product p when p.GetType().Name == "Multiply":
                    {
                        int[] refs = Refs(p.Terms);
                        id = Define(x, Tag.Multiply);
                        Write(refs);
                        return id;
                    }
                    case Binary b when b.GetType() == typeof(Power) || b.GetType() == typeof(Arrow) || b.GetType() == typeof(Equal) || b.GetType() == typeof(Binary):
                    {
                        int l = Ref(b.Left), r = Ref(b.Right);
                        Tag tag = b is Power ? Tag.Power : b is Arrow ? Tag.Arrow : b is Equal ? Tag.Equal : Tag.Binary;
                        id = Define(x, tag);
                        if (tag == Tag.Binary)
                            w.Write((int)b.Operator);
                        w.Write(l);
                        w.Write(r);
                        return id;
                    }
                    case Unary u when u.GetType() == typeof(Unary):
                    {
                        int o = Ref(u.Operand);
                        id = Define(x, Tag.Unary);
                        w.Write((int)u.Operator);
                        w.Write(o);
                        return id;
                    }
                    default:
                        throw new NotSupportedException("Can't serialize expression of type " + x.GetType().Name);
                }
            }

            public byte[] ToArray()
            {
                w.Write((byte)Tag.End);
                w.Flush();
                Root.Flush();
                using (MemoryStream result = new MemoryStream())
                using (BinaryWriter header = new BinaryWriter(result))
                {
                    header.Write(Magic);
                    header.Write(Version);
                    header.Write(next);
                    header.Write(records.GetBuffer(), 0, (int)records.Length);
                    header.Write(rootStream.GetBuffer(), 0, (int)rootStream.Length);
                    header.Flush();
                    return result.ToArray();
                }
            }
        }

        // Compares objects by reference (System.Collections.Generic.ReferenceEqualityComparer isn't available in .NET
        // Standard).
        private sealed class IdentityComparer : IEqualityComparer<object>
        {
            public new bool Equals(object x, object y) { return ReferenceEquals(x, y); }
            public int GetHashCode(object x) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(x); }
        }

        private sealed class Reader
        {
            private readonly BinaryReader r;
            public BinaryReader Root { get { return r; } }
            private readonly object[] items;

            public Reader(byte[] Data)
            {
                r = new BinaryReader(new MemoryStream(Data), Encoding.UTF8);
                if (r.ReadInt32() != Magic)
                    throw new InvalidDataException("Not a serialized solution.");
                int version = r.ReadInt32();
                if (version != Version)
                    throw new InvalidDataException("Unsupported serialized solution version " + version);
                items = new object[r.ReadInt32()];

                int next = 0;
                for (Tag tag = (Tag)r.ReadByte(); tag != Tag.End; tag = (Tag)r.ReadByte())
                    items[next++] = ReadItem(tag);
            }

            public Expression Get(int Id) { return (Expression)items[Id]; }

            public List<T> ReadRefs<T>() where T : Expression
            {
                int count = r.ReadInt32();
                List<T> result = new List<T>(count);
                for (int i = 0; i < count; ++i)
                    result.Add((T)Get(r.ReadInt32()));
                return result;
            }

            private List<Expression> ReadExpressions()
            {
                int count = r.ReadInt32();
                List<Expression> result = new List<Expression>(count);
                for (int i = 0; i < count; ++i)
                    result.Add(Get(r.ReadInt32()));
                return result;
            }

            private object ReadItem(Tag tag)
            {
                switch (tag)
                {
                    case Tag.UnknownFunction:
                    {
                        string name = r.ReadString();
                        int count = r.ReadInt32();
                        Variable[] parameters = new Variable[count];
                        for (int i = 0; i < count; ++i)
                            parameters[i] = Variable.New(r.ReadString());
                        // The Newton iteration delta function is compared by reference.
                        Expression delta = NewtonIteration.Delta(0);
                        if (delta is Call dc && dc.Target.Name == name && count == 1)
                            return dc.Target;
                        return UnknownFunction.New(name, parameters);
                    }
                    case Tag.LookupTableFunction:
                    {
                        string name = r.ReadString();
                        return Triode.ResolveLut(name) ?? throw new InvalidDataException("Unknown lookup table function " + name);
                    }
                    case Tag.GlobalFunction:
                        // Resolved when it is called, the overload depends on the arguments.
                        return new GlobalFunctionName(r.ReadString());
                    case Tag.Constant:
                        return Constant.New(ParseReal(r.ReadString()));
                    case Tag.Variable:
                        return Variable.New(r.ReadString());
                    case Tag.Call:
                    {
                        object f = items[r.ReadInt32()];
                        List<Expression> args = ReadExpressions();
                        Function target = f is GlobalFunctionName g ? Namespace.Global.Resolve(g.Name, args) : (Function)f;
                        return Call.New(target, args);
                    }
                    case Tag.Add:
                        return Sum.New(ReadExpressions());
                    case Tag.Multiply:
                        return Product.New(ReadExpressions());
                    case Tag.Power:
                    {
                        Expression l = Get(r.ReadInt32()), rr = Get(r.ReadInt32());
                        return Power.New(l, rr);
                    }
                    case Tag.Arrow:
                    {
                        Expression l = Get(r.ReadInt32()), rr = Get(r.ReadInt32());
                        return Arrow.New(l, rr);
                    }
                    case Tag.Equal:
                    {
                        Expression l = Get(r.ReadInt32()), rr = Get(r.ReadInt32());
                        return Equal.New(l, rr);
                    }
                    case Tag.Binary:
                    {
                        Operator op = (Operator)r.ReadInt32();
                        Expression l = Get(r.ReadInt32()), rr = Get(r.ReadInt32());
                        return Binary.New(op, l, rr);
                    }
                    case Tag.Unary:
                    {
                        Operator op = (Operator)r.ReadInt32();
                        return Unary.New(op, Get(r.ReadInt32()));
                    }
                    case Tag.LinearCombination:
                    {
                        int count = r.ReadInt32();
                        var terms = new List<KeyValuePair<Expression, Expression>>(count);
                        for (int i = 0; i < count; ++i)
                        {
                            Expression k = Get(r.ReadInt32()), v = Get(r.ReadInt32());
                            terms.Add(new KeyValuePair<Expression, Expression>(k, v));
                        }
                        return LinearCombination.New(terms);
                    }
                    default:
                        throw new InvalidDataException("Unknown tag " + tag);
                }
            }

            private sealed class GlobalFunctionName
            {
                public readonly string Name;
                public GlobalFunctionName(string Name) { this.Name = Name; }
            }
        }
    }
}
