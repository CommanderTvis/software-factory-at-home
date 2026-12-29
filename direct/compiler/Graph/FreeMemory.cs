// Сколько памяти ещё может взять процесс: остаток машины и остатки всех групп cgroup, в которые он входит. Предел, известный среде,
// ничего не говорит о соседях: два компилятора сразу видят каждый всю машину.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace ILCompiler
{
    internal static class FreeMemory
    {
        private sealed record Group(string Usage, string Statistics, string Cache, long Limit);

        private static readonly List<Group> s_groups = Groups();

        /// <summary>Мегабайты; long.MaxValue, если узнать нельзя.</summary>
        public static long Megabytes()
        {
            long free = Field("/proc/meminfo", "MemAvailable:") is { } machine ? machine >> 10 : long.MaxValue;
            foreach (Group group in s_groups)
            {
                // Файлы, которые давно не читали, система отдаст по первой просьбе.
                if (Number(group.Usage) is { } usage)
                    free = Math.Min(free, group.Limit - usage + (Field(group.Statistics, group.Cache) ?? 0) >> 20);
            }
            return Math.Max(0, free);
        }

        /// <summary>Память машины или самый тесный предел.</summary>
        public static long TotalMegabytes()
        {
            long total = Field("/proc/meminfo", "MemTotal:") is { } machine ? machine >> 10 : long.MaxValue;
            foreach (Group group in s_groups)
                total = Math.Min(total, group.Limit >> 20);
            return total;
        }

        private static List<Group> Groups()
        {
            var groups = new List<Group>();
            string[] lines;
            try
            {
                lines = File.ReadAllLines("/proc/self/cgroup");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return groups;
            }
            foreach (string line in lines)
            {
                // «номер:контроллеры:путь»; у второй версии контроллеров нет.
                string[] parts = line.Split(':', 3);
                if (parts.Length != 3)
                    continue;
                bool second = parts[1].Length == 0;
                if (!second && Array.IndexOf(parts[1].Split(','), "memory") < 0)
                    continue;
                string root = second ? "/sys/fs/cgroup" : "/sys/fs/cgroup/memory";
                // Внутри контейнера путь может быть чужим, тогда сгодится то, что найдётся выше: корень там это сам контейнер.
                for (string path = parts[2]; ; path = path[..Math.Max(0, path.LastIndexOf('/'))])
                {
                    string directory = root + path.TrimEnd('/');
                    if (Number($"{directory}/{(second ? "memory.max" : "memory.limit_in_bytes")}") is { } limit && limit < 1L << 50)
                        groups.Add(new Group($"{directory}/{(second ? "memory.current" : "memory.usage_in_bytes")}", $"{directory}/memory.stat", second ? "inactive_file" : "total_inactive_file", limit));
                    if (path.Trim('/').Length == 0)
                        break;
                }
            }
            return groups;
        }

        private static long? Number(string file)
        {
            try
            {
                return long.TryParse(File.ReadAllText(file).AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long value) ? value : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static long? Field(string file, string name)
        {
            try
            {
                foreach (string line in File.ReadLines(file))
                {
                    if (!line.StartsWith(name, StringComparison.Ordinal) || line.Length == name.Length || line[name.Length] != ' ')
                        continue;
                    ReadOnlySpan<char> value = line.AsSpan(name.Length).Trim();
                    int end = value.IndexOf(' ');
                    return long.Parse(end < 0 ? value : value[..end], CultureInfo.InvariantCulture);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
            return null;
        }
    }
}
