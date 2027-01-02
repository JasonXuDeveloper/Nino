using System.Runtime.CompilerServices;
using Nino.Core.CompilerServices;

namespace Nino.Core.Internal
{
    /// <summary>
    /// What a registered formatter says of its values, for the collections composed over its type's
    /// <see cref="CachedFormatter{T}"/> (#638): a formatter Nino may not name, another assembly's, is reached only
    /// through its <see cref="NinoFormatterBase{T}"/>, and a collection of its values takes the kernels these facts
    /// pick, whichever of the two was used first. One object with every answer, so that a new kernel asks nothing more
    /// of the formatter than <see cref="NinoFormatterBase{T}.Facts"/>.
    /// </summary>
    /// <remarks>Read once for a type, into the <c>static readonly</c> fields the hot paths test
    /// (<see cref="NinoKind{TFormatter}"/>, <see cref="NinoKind{T, TFormatter}"/>,
    /// <see cref="NinoBlockPlan{T, TFormatter}"/>): to the JIT, a field of this object is a load and never a constant.
    /// Raw values are not told here but by <see cref="NinoFormatterBase{T}.IsRaw"/>
    /// (<see cref="RawFormatter{T, TFormatter}"/>): their layout says the rest.</remarks>
    internal sealed class NinoFormatterFacts
    {
        /// <summary>
        /// Nothing: its values are written and read one by one. Of a type without a formatter, of a formatter that
        /// counts the depth of each value, and of a raw <c>T?</c>, whose slot in a collection has other bytes than one
        /// value.
        /// </summary>
        public static readonly NinoFormatterFacts None = new NinoFormatterFacts();

        private NinoFormatterFacts()
        {
        }

        /// <summary><see cref="INinoFormatter{T}.FixedSize"/>.</summary>
        public int FixedSize { get; private set; } = -1;

        /// <summary><see cref="INinoFormatter{T}.BlockMap"/>, where the values are blocks.</summary>
        public NinoBlockMap BlockMap { get; private set; }

        /// <summary><see cref="NinoKind{TFormatter}.Runs"/>.</summary>
        public bool Runs { get; private set; }

        /// <summary><see cref="NinoKind{TFormatter}.KeyedRuns"/>.</summary>
        public bool KeyedRuns { get; private set; }

        /// <summary><see cref="NinoKind{TFormatter}.KeyItemRuns"/>.</summary>
        public bool KeyItemRuns { get; private set; }

        /// <summary><see cref="NinoKind{TFormatter}.WordKeyRuns"/>.</summary>
        public bool WordKeyRuns { get; private set; }

        /// <summary><see cref="NinoKind{TFormatter}.ReadRuns"/>.</summary>
        public bool ReadRuns { get; private set; }

        /// <summary><see cref="NinoKind{TFormatter}.KeyedReadRuns"/>.</summary>
        public bool KeyedReadRuns { get; private set; }

        /// <summary><see cref="NinoKind{TFormatter}.IntKeyedReadRuns"/>.</summary>
        public bool IntKeyedReadRuns { get; private set; }

        /// <summary><see cref="NinoKind{TFormatter}.Flat"/>.</summary>
        public bool Flat { get; private set; }

        /// <summary>What <typeparamref name="TFormatter"/> says of its values. Asked of its members, not of
        /// <see cref="NinoKind{T, TFormatter}"/> or the block plan: this is compiled ahead of time for every registered
        /// type, and they bring the tables of the kernels along.</summary>
        public static NinoFormatterFacts Of<T, TFormatter>() where TFormatter : struct, INinoFormatter<T>
        {
            if (default(TFormatter).SlotStride > 0)
                return None;
            int size = default(TFormatter).FixedSize;
            return new NinoFormatterFacts
            {
                FixedSize = size,
                BlockMap = size > 0 && !RuntimeHelpers.IsReferenceOrContainsReferences<T>()
                    ? default(TFormatter).BlockMap()
                    : null,
                Runs = NinoKind<TFormatter>.Runs,
                KeyedRuns = NinoKind<TFormatter>.KeyedRuns,
                KeyItemRuns = NinoKind<TFormatter>.KeyItemRuns,
                WordKeyRuns = NinoKind<TFormatter>.WordKeyRuns,
                ReadRuns = NinoKind<TFormatter>.ReadRuns,
                KeyedReadRuns = NinoKind<TFormatter>.KeyedReadRuns,
                IntKeyedReadRuns = NinoKind<TFormatter>.IntKeyedReadRuns,
                Flat = NinoKind<TFormatter>.Flat,
            };
        }
    }
}
