using Microsoft.CodeAnalysis;

[Generator]
public sealed class Broken : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterPostInitializationOutput(static output => output.AddSource("Broken.g.cs", "internal static class Broken { public const int X = ; }"));
}
