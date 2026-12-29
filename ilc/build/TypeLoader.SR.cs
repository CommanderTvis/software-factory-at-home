// В репозитории runtime эту часть класса SR порождает Arcade из Resources/Strings.resx.
namespace FxResources.System.Private.TypeLoader
{
    internal static class SR { }
}

namespace System
{
    internal static partial class SR
    {
        private static global::System.Resources.ResourceManager s_resourceManager;

        internal static global::System.Resources.ResourceManager ResourceManager =>
            s_resourceManager ??= new global::System.Resources.ResourceManager(typeof(FxResources.System.Private.TypeLoader.SR));

        internal static string AmbiguousMatchException_Assembly => GetResourceString("AmbiguousMatchException_Assembly");
        internal static string Argument_AddingDuplicateWithKey => GetResourceString("Argument_AddingDuplicateWithKey");
        internal static string Argument_AddingDuplicate => GetResourceString("Argument_AddingDuplicate");
        internal static string FileLoadException_RefDefMismatch => GetResourceString("FileLoadException_RefDefMismatch");
        internal static string FileNotFound_AssemblyNotFound => GetResourceString("FileNotFound_AssemblyNotFound");
    }
}
