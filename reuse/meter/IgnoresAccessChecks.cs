using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo("Microsoft.CodeAnalysis")]
[assembly: IgnoresAccessChecksTo("Microsoft.CodeAnalysis.CSharp")]

namespace System.Runtime.CompilerServices
{
    /// <summary>Рантайм узнаёт атрибут по имени и открывает сборке internal-члены указанной сборки.</summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute(string assemblyName) : Attribute
    {
        public string AssemblyName { get; } = assemblyName;
    }
}
