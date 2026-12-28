using System.Collections.Generic;
using System.Linq;
using Nino.Codegen.Model;

namespace Nino.Codegen.Targets
{
    public sealed partial class TypeScriptTarget
    {
        /// <summary><see cref="CodegenModel.Nests"/>, among the types written.</summary>
        internal bool Nests(TypeModel type) => _model.Nests(type, _supported.Contains);

        private readonly HashSet<TypeModel> _warnedDeferrable = new();

        /// <summary>
        /// Whether .NET defers the body of the class <paramref name="type"/> past 128 open bodies (else it reads and
        /// writes it in place, up to 512): <c>Deferrable</c> in its published layout. A class built by its
        /// constructor, or compared by value, is not deferred. A layout from a generator older than the property
        /// leaves it out: such a class is taken to be deferred, as most are.
        /// </summary>
        internal bool Deferrable(TypeModel type)
        {
            if (type.Deferrable is { } deferrable)
                return deferrable;
            if (_warnedDeferrable.Add(type))
                Warnings.Add($"{type.FullName}: its layout does not say whether it is deferrable (built with an " +
                             "older Nino); its bodies are taken to be deferred past 128 nested bodies, as most " +
                             "classes are.");
            return true;
        }

        /// <summary>The supported layout of the nearest base class, whose TypeScript class this one extends.</summary>
        internal TypeModel? BaseLayout(TypeModel type)
        {
            for (var t = type.BaseType; t != null; t = t.BaseType)
            {
                if (_supported.Contains(t))
                    return t;
            }

            return null;
        }

        internal bool InHierarchy(TypeModel type) =>
            BaseLayout(type) != null ||
            _model.Types.Any(t => !t.IsInterface && _supported.Contains(t) && BaseLayout(t) == type);

        internal IEnumerable<TypeModel> SupportedInterfaces(TypeModel type) =>
            type.Interfaces.Where(_supported.Contains);

        /// <summary>The concrete types written behind the type id of <paramref name="type"/>.</summary>
        internal List<TypeModel> RegisteredAssignable(TypeModel type) =>
            Registered(_supported.Where(type.IsAssignableFrom)).ToList();
    }
}
