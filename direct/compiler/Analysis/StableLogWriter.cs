// При параллельной разметке предупреждения возникают в порядке работы потоков. Здесь они копятся и печатаются
// по окончании разметки в порядке текста, поэтому вывод одинаков от запуска к запуску.
using System;
using System.Collections.Generic;

using ILCompiler.DependencyAnalysisFramework;
using ILCompiler.Logging;

namespace ILCompiler
{
    internal sealed class StableLogWriter : ILogWriter
    {
        private readonly ILogWriter _writer;
        private readonly List<(string Text, Action Write)> _waiting = new();

        private StableLogWriter(ILogWriter writer)
        {
            _writer = writer;
            ParallelGraph.MarkingEnded += Flush;
        }

        public static ILogWriter Wrap(ILogWriter writer) => ParallelGraph.Enabled ? new StableLogWriter(writer) : writer;

        public void WriteMessage(MessageContainer message) => Add(message, () => _writer.WriteMessage(message));
        public void WriteWarning(MessageContainer warning) => Add(warning, () => _writer.WriteWarning(warning));
        public void WriteError(MessageContainer error) => Add(error, () => _writer.WriteError(error));

        private void Add(MessageContainer message, Action write)
        {
            if (ParallelGraph.Marking)
            {
                string text = message.ToMSBuildString();
                lock (_waiting)
                    _waiting.Add((text, write));
            }
            else
            {
                write();
            }
        }

        private void Flush()
        {
            lock (_waiting)
            {
                _waiting.Sort(static (x, y) => string.CompareOrdinal(x.Text, y.Text));
                foreach ((_, Action write) in _waiting)
                    write();
                _waiting.Clear();
            }
        }
    }
}
