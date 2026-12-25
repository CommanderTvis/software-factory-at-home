using Microsoft.CodeAnalysis;

namespace Gen;

/// <summary>Для каждого класса с базовым типом создаёт константу с его именем: вывод зависит от исходников проекта.</summary>
[Generator]
public sealed class NamesGenerator 
{
}
