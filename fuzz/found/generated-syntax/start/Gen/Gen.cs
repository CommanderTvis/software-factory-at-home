using Microsoft.CodeAnalysis;

[Generator]
public class Gen : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterPostInitializationOutput(output => output.AddSource("Made.cs", "class Made; }"));
}
