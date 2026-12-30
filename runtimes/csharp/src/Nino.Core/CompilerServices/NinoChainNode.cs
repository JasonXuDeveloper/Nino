using System.ComponentModel;

namespace Nino.Core.CompilerServices
{
    /// <summary>
    /// For Nino's own collections and packages (Nino.Immutable): the fields of a node that holds an element and the next
    /// node, in the order the BCL's stacks declare them, so that the runtime lays both out alike
    /// (<see cref="NinoGathered.WriteChain{T,TFormatter}"/>).
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class NinoChainNode<T>
    {
#pragma warning disable CA1051, CS0649 // Fields, not properties: they mirror another class's, read through Unsafe.As.
        /// <summary>The element.</summary>
        public T Value;

        /// <summary>The next node.</summary>
        public NinoChainNode<T> Next;
#pragma warning restore CA1051, CS0649
    }
}
