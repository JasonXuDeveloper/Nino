using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Nino.Codegen.Model;

namespace Nino.Codegen.Targets
{
    /// <summary>
    /// What every language's target does the same way: which of the model's types it writes (leaving out, with a
    /// warning, a type it cannot express and every type holding one), the warnings, and the names of the generated
    /// types. Each target says what it cannot express (<see cref="Problem"/>, <see cref="CheckType"/>) and how it
    /// names a type (<see cref="BaseName"/>, <see cref="Qualified"/>, <see cref="Reserved"/>).
    /// </summary>
    public abstract class CodegenTarget
    {
        private protected readonly CodegenModel _model;

        /// <summary>The types written, once <see cref="ResolveSupported"/> has run.</summary>
        private protected readonly HashSet<TypeModel> _supported = new();

        private readonly Dictionary<Type, string> _names = new();

        private readonly Dictionary<string, int> _shapeNumbers = new(StringComparer.Ordinal);

        protected CodegenTarget(CodegenModel model) => _model = model;

        /// <summary><see cref="CodegenModel.Counted"/>.</summary>
        internal bool Counted(TypeModel type) => _model.Counted(type);

        /// <summary><see cref="CodegenModel.OpensBodies"/>, among the types written.</summary>
        internal bool OpensBodies(ValueModel value) => _model.OpensBodies(value, _supported.Contains);

        /// <summary><see cref="CodegenModel.Nests"/>, among the types written.</summary>
        internal bool Nests(TypeModel type) => _model.Nests(type, _supported.Contains);

        /// <summary>
        /// The number in the names of the functions shared by every value of one shape (by its identity), the same for
        /// all of them (reading, writing...): the next one when the shape has none yet.
        /// </summary>
        private protected string ShapeNumber(string identity)
        {
            if (!_shapeNumbers.TryGetValue(identity, out int number))
                _shapeNumbers[identity] = number = _shapeNumbers.Count;
            return number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public List<string> Warnings { get; } = new();

        /// <summary>The top-level values to write codecs of (<c>--roots</c>: name and type), resolved by <see cref="ResolveRoots"/>.</summary>
        public IReadOnlyList<KeyValuePair<string, string>> RootRequests { get; set; } =
            Array.Empty<KeyValuePair<string, string>>();

        /// <summary>
        /// The roots requested (<see cref="RootRequests"/>) as the model sees them. Throws an
        /// <see cref="ArgumentException"/> for a type the assembly and its references do not have, a [NinoType]
        /// or a type named twice, since the command line asked for it by name.
        /// </summary>
        private protected List<RootModel> ResolveRoots()
        {
            var roots = new List<RootModel>();
            foreach (var r in RootRequests)
            {
                var type = _model.ResolveType(r.Value) ?? throw new ArgumentException(
                    $"--roots: {r.Key}={r.Value}: no such type in the assembly or the assemblies it references " +
                    "(write its runtime-form name: System.Int32[], System.Collections.Generic.List<Namespace.Item>).");
                if (_model.Types.Any(t => t.Clr == type))
                    throw new ArgumentException(
                        $"--roots: {r.Key}={r.Value}: a [NinoType], which has its codec already.");
                if (RootRequests.FirstOrDefault(o => _model.ResolveType(o.Value) == type).Key is { } first && first != r.Key)
                    throw new ArgumentException($"--roots: {r.Key} and {first} name the same type, {r.Value}.");
                roots.Add(new RootModel(r.Key, type, _model.RootValue(type)));
            }

            return roots;
        }

        /// <summary>The roots written, once <see cref="ResolveTypes"/> has run.</summary>
        private protected readonly List<RootModel> _roots = new();

        /// <summary>The collections of themselves shaping met (<see cref="Named"/>).</summary>
        private protected readonly List<NamedCollection> _namedCollections = new();

        /// <summary>
        /// The collection of itself <paramref name="value"/> is (<see cref="ValueKind.Named"/>): listed before what it
        /// holds is shaped, which is itself again.
        /// </summary>
        private protected NamedCollection Named(ValueModel value)
        {
            var collection = _model.NamedCollections[value.ClrName];
            if (_namedCollections.Find(n => n.Model == collection) is { } met)
                return met;
            int count = _namedCollections.Count;
            var named = new NamedCollection(this, collection);
            _namedCollections.Add(named);
            try
            {
                named.Value = ShapeValue(collection);
                return named;
            }
            catch (UnsupportedException)
            {
                // Those it holds go with it: they hold it.
                _namedCollections.RemoveRange(count, _namedCollections.Count - count);
                throw;
            }
        }

        /// <summary>The language, as the warnings name it.</summary>
        protected abstract string Language { get; }

        /// <summary>What a target throws when shaping a value it cannot express: the message is the reason.</summary>
        protected sealed class UnsupportedException : Exception
        {
            public UnsupportedException(string message) : base(message)
            {
            }
        }

        protected void Warn(TypeModel type, string reason) =>
            Warnings.Add($"{type.FullName} is not written to {Language}: {reason}.");

        protected void WarnClosed(ClosedTypeModel closed, string reason) =>
            Warnings.Add($"{closed.RuntimeName} is left out of the polymorphic slots in {Language}: {reason}.");

        // ---------------------------------------------------------------- which types

        /// <summary>Why a type cannot be written whatever it holds (its declaration alone), or null.</summary>
        protected virtual string? Problem(TypeModel type) => type.SlotProblem ?? type.UnionProblem ?? TrackingProblem(type);

        /// <summary>Reference tracking of a generic type, which no target writes.</summary>
        protected static string? TrackingProblem(TypeModel type) => type.TrackReferences && type.IsGenericDefinition
            ? "reference tracking (trackReferences) of a generic type is not supported"
            : null;

        /// <summary>Shapes everything a type holds, throwing <see cref="UnsupportedException"/> for what it cannot.</summary>
        protected abstract void CheckType(TypeModel type);

        /// <summary>Shapes a value outside the types (a root, a collection of itself), as <see cref="CheckType"/> does.</summary>
        protected abstract object ShapeValue(ValueModel value);

        /// <summary>Forgets what shaping met (enums, helpers, slots...), before each check of the types and roots.</summary>
        protected abstract void Reset();

        /// <summary>What is forgotten once the types are resolved: <see cref="Reset"/> unless a target keeps some.</summary>
        protected virtual void ResetResolved() => Reset();

        /// <summary>Why <paramref name="shape"/> cannot shape something, or null.</summary>
        private static string? Reason(Action shape)
        {
            try
            {
                shape();
                return null;
            }
            catch (UnsupportedException e)
            {
                return e.Message;
            }
        }

        /// <summary>
        /// Fills <see cref="_supported"/> and <see cref="_roots"/>: the types without a <see cref="Problem"/> and the
        /// roots requested, less those holding a type left out, until everything left can be written.
        /// </summary>
        private void ResolveSupported()
        {
            foreach (var type in _model.Types)
            {
                string? reason = Problem(type);
                if (reason == null)
                    _supported.Add(type);
                else
                    Warn(type, reason);
            }

            _roots.AddRange(ResolveRoots());
            do
                Reset();
            while (LeaveOut());
        }

        /// <summary>Leaves out the first type or root that cannot be written, with a warning: whether there was one.</summary>
        private bool LeaveOut()
        {
            foreach (var type in _model.Types.Where(_supported.Contains))
                if (Reason(() => CheckType(type)) is { } reason)
                {
                    _supported.Remove(type);
                    Warn(type, reason);
                    return true;
                }

            foreach (var root in _roots)
                if (Reason(() => ShapeValue(root.Value)) is { } reason)
                {
                    _roots.Remove(root);
                    Warnings.Add($"root {root.Name} ({root.RuntimeName}) is not written to {Language}: {reason}.");
                    return true;
                }

            return false;
        }

        /// <summary>
        /// The closed generic types the assembly names (<see cref="CodegenModel.ClosedTypes"/>) whose definition is
        /// written and whose arguments the target can express (<see cref="ShapeClosed"/>), once <see cref="ResolveTypes"/>
        /// has run: written behind their type ids, in the polymorphic slots they are assignable to.
        /// </summary>
        private protected readonly HashSet<ClosedTypeModel> _closedSupported = new();

        /// <summary>Shapes a closed generic type in a slot, throwing <see cref="UnsupportedException"/> for what it cannot.</summary>
        protected abstract void ShapeClosed(ClosedTypeModel closed);

        /// <summary>
        /// What is forgotten once the closed generic types are shaped: <see cref="ResetResolved"/> unless a target keeps
        /// their shapes.
        /// </summary>
        protected virtual void ResetClosed() => ResetResolved();

        /// <summary>The enums and raw structs shaping met, which are named with the types.</summary>
        protected abstract IEnumerable<object> Declared { get; }

        /// <summary>
        /// What every target's rendering starts with: the types and roots written (<see cref="ResolveSupported"/>), the
        /// closed generic types (<see cref="_closedSupported"/>) and the names of everything declared, which a root's
        /// may not be. Returns the types written, in the model's order, with everything they hold shaped under those
        /// names: the raw structs, enums and slots a target lists before its template asks for a type.
        /// </summary>
        private protected List<TypeModel> ResolveTypes()
        {
            // Named together, although a target forgets some in between: two of one simple name take their namespaces.
            var declared = new List<object>();
            void Declare() => declared.AddRange(Declared.Concat(_namedCollections));

            ResolveSupported();
            Declare();
            ResetResolved();
            foreach (var closed in _model.ClosedTypes.Where(c => _supported.Contains(c.Definition)))
            {
                if (Reason(() => ShapeClosed(closed)) is { } reason)
                    WarnClosed(closed, reason);
                else
                    _closedSupported.Add(closed);
            }

            Declare();
            ResetClosed();
            var types = _model.Types.Where(_supported.Contains).ToList();
            AssignNames(types.Concat(declared));
            if (_roots.Find(r => Names.Contains(r.Name, StringComparer.Ordinal) || Reserved(r.Name)) is { } root)
                throw new ArgumentException($"--roots: {root.Name} is the name of a generated type; choose another.");
            types.ForEach(CheckType);
            return types;
        }

        // ---------------------------------------------------------------- names

        /// <summary>A type's name before it is made unique (<see cref="TypeNames.Definition"/> in the language's form).</summary>
        protected abstract string BaseName(Type type);

        /// <summary>The name of a type that shares its <see cref="BaseName"/> with another: with its namespace.</summary>
        protected abstract string Qualified(Type type, string name);

        /// <summary>Whether a name is the language's or the generated code's own (then it takes a <c>Type</c> suffix).</summary>
        protected virtual bool Reserved(string name) => false;

        /// <summary><see cref="BaseName"/>, a closed generic collection's as every language names one (<see cref="TypeNames.Closed"/>).</summary>
        private string SimpleName(object declared) => declared is NamedCollection { Model.Clr.IsGenericType: true } named
            ? TypeNames.Closed(named.Model.Clr)
            : BaseName(Clr(declared));

        /// <summary>Names what is generated (types, enums, raw structs, collections of themselves): unique, none reserved.</summary>
        private void AssignNames(IEnumerable<object> declared)
        {
            var all = declared.DistinctBy(Clr).ToList();
            var simple = all.ToLookup(SimpleName);
            var used = new HashSet<string>(StringComparer.Ordinal);
            // Non-generic types first, so a generic type of the same name (Envelope and Envelope<T> in one namespace)
            // is the one that takes its arity (Envelope1).
            foreach (var item in all.OrderBy(d => Clr(d).IsGenericTypeDefinition))
            {
                var type = Clr(item);
                string name = SimpleName(item);
                if (simple[name].Count() > 1)
                    name = Qualified(type, name);
                if (used.Contains(Unreserved(name)) && type.IsGenericTypeDefinition)
                    name += type.GetGenericArguments().Length.ToString(CultureInfo.InvariantCulture);
                name = Unreserved(name);
                string unique = name;
                for (int n = 2; !used.Add(unique); n++)
                    unique = name + n.ToString(CultureInfo.InvariantCulture);
                _names[type] = unique;
            }
        }

        private string Unreserved(string name) => Reserved(name) ? name + "Type" : name;

        /// <summary>The generated name of a type, enum, raw struct or collection of itself.</summary>
        internal string Name(object declared) =>
            _names.TryGetValue(Clr(declared), out var name) ? name : SimpleName(declared);

        /// <summary>The names given so far.</summary>
        protected IEnumerable<string> Names => _names.Values;

        private static Type Clr(object declared) => declared switch
        {
            TypeModel t => t.Clr,
            EnumModel e => e.Clr,
            RawStructModel s => s.Clr,
            NamedCollection n => n.Model.Clr,
            _ => throw new ArgumentException(declared.ToString()),
        };
    }

    /// <summary>
    /// A collection of itself (<c>class Tree : List&lt;Tree&gt;</c>), a type of its own in every language: reading it
    /// counts its nesting, which no class body does.
    /// </summary>
    public sealed class NamedCollection
    {
        private readonly CodegenTarget _target;

        internal NamedCollection(CodegenTarget target, ValueModel model)
        {
            _target = target;
            Model = model;
        }

        /// <summary>The collection as <see cref="CodegenModel.NamedCollections"/> has it.</summary>
        internal ValueModel Model { get; }

        public string Name => _target.Name(this);

        public string FullName => Model.ClrName;

        /// <summary>Whether reading it may open a class body (<see cref="CodegenModel.OpensBodies"/>).</summary>
        public bool OpensBodies => _target.OpensBodies(Model);

        /// <summary>The collection as the target shapes it: null until then, for what it holds.</summary>
        public object? Value { get; internal set; }
    }
}
