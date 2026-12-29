// Какие сборки могут измениться, пока процесс живёт. Файлы из пакетов NuGet неизменны, остальные отслеживаются.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;

namespace ILCompiler
{
    public static class ResidentFiles
    {
        public readonly record struct Stamp(DateTime Written, long Size);

        private static readonly ConcurrentDictionary<string, Stamp> s_opened = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, bool> s_packages = new(StringComparer.Ordinal);

        /// <summary>Отслеживаемые сборки, которые компилятор читал, и их отметки до чтения.</summary>
        internal static KeyValuePair<string, Stamp>[] Opened => s_opened.ToArray();

        internal static void Update(string path, Stamp stamp) => s_opened[path] = stamp;

        /// <summary>Файл символов каждой отслеживаемой сборки, даже если его пока нет, и отметка до чтения.</summary>
        private static readonly ConcurrentDictionary<string, (string Path, Stamp Stamp)> s_symbols = new(StringComparer.Ordinal);

        internal static void OpeningSymbols(string path, string symbols) => s_symbols[path] = (symbols, StampOf(symbols));

        internal static bool SymbolsChanged(string path) => s_symbols.TryGetValue(path, out var symbols) && StampOf(symbols.Path) != symbols.Stamp;

        /// <summary>Вызывается перед чтением сборки. Ложь означает обычное чтение: файл не изменится.</summary>
        internal static bool Opening(string path)
        {
            if (!Resident.Enabled || !IsTracked(path))
                return false;
            s_opened.TryAdd(path, StampOf(path));
            return true;
        }

        public static Stamp StampOf(string path)
        {
            var file = new FileInfo(path);
            return new Stamp(file.LastWriteTimeUtc, file.Exists ? file.Length : -1);
        }

        public static bool IsTracked(string path) => !IsPackage(Path.GetDirectoryName(Path.GetFullPath(path)));

        // NuGet кладёт этот файл в корень каждого распакованного пакета.
        private static bool IsPackage(string directory)
        {
            if (directory == null)
                return false;
            if (!s_packages.TryGetValue(directory, out bool package))
                s_packages[directory] = package = File.Exists(Path.Combine(directory, ".nupkg.metadata")) || IsPackage(Path.GetDirectoryName(directory));
            return package;
        }
    }
}
