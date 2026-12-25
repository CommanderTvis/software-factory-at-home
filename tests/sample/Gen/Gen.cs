using Microsoft.CodeAnalysis;

[Generator]
public sealed class ValueGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterPostInitializationOutput(static output =>
            output.AddSource("Generated.g.cs", "namespace Core { internal static class Generated { public const int Value = 42; } file static class Hidden { } }"));
}
