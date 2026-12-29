using Internal.TypeSystem;

namespace ILCompiler
{
    /// <summary>Узел с телом метода, которое можно вычислить заново.</summary>
    public interface IResidentMethodNode
    {
        MethodDesc Method { get; }
        void Reset();
    }
}
