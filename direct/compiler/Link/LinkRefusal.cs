using System;

namespace ILCompiler.DirectLink
{
    /// <summary>То, чего компоновщик не умеет. Никогда не превращается в молча неверную программу: сборка останавливается с этим текстом.</summary>
    public sealed class LinkRefusal : Exception
    {
        public LinkRefusal(string message) : base(message) { }

        /// <summary>ILC печатает и Message, и ToString(): стек вызовов здесь ничего не объясняет.</summary>
        public override string ToString() => "прямая компоновка отказалась, программа не записана";
    }
}
