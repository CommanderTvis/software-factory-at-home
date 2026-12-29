using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ILCompiler.DirectLink
{
    internal enum InputKind { Object, Archive, Shared }

    internal sealed record LinkInput(string Path, InputKind Kind, bool AsNeeded, bool Whole, ReadOnlyMemory<byte> Data);

    /// <summary>
    /// Аргументы, которые штатная сборка передаёт clang: библиотеки и ключи компоновщика.
    /// Каждый ключ либо понят, либо отказ: молча пропустить ключ значит собрать не ту программу.
    /// </summary>
    internal sealed class LinkArguments
    {
        private static readonly string[] s_directories =
        [
            "/usr/local/lib/x86_64-linux-gnu", "/usr/local/lib64", "/usr/local/lib", "/lib/x86_64-linux-gnu", "/usr/lib/x86_64-linux-gnu", "/lib64", "/usr/lib64", "/lib", "/usr/lib",
        ];

        /// <summary>С glibc 2.34 эти библиотеки пусты, их функции в libc.</summary>
        private static readonly string[] s_insideLibc = ["dl", "rt", "pthread", "util"];

        public readonly List<LinkInput> Inputs = new();
        public readonly List<string> Undefined = new();
        public readonly List<string> Exported = new();
        public readonly List<string> RunPath = new();
        /// <summary>Понятые ключи, влияющие на результат: часть ключа кеша.</summary>
        public readonly List<string> Effective = new();
        public ulong StackSize;

        private readonly List<string> _directories = new();
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly string _exportsFile;
        private bool _asNeeded, _whole, _static;

        /// <param name="exportsFile">Файл экспорта, который пишет сам ILC: его содержимое приходит к нам напрямую.</param>
        public LinkArguments(IEnumerable<string> lines, string exportsFile)
        {
            _exportsFile = exportsFile == null ? null : Path.GetFullPath(exportsFile);
            var tokens = new List<string>();
            foreach (string line in lines)
            {
                string text = line.Trim();
                if (text.Length == 0)
                    continue;
                if (text.Contains(' ') && File.Exists(text))
                    tokens.Add(text);
                else
                    Split(text, tokens);
            }

            // Пути поиска действуют на все -l независимо от порядка.
            for (int i = 0; i < tokens.Count; i++)
                if (tokens[i].StartsWith("-L", StringComparison.Ordinal))
                    _directories.Add(tokens[i].Length > 2 ? tokens[i][2..] : tokens[++i]);
            _directories.AddRange(s_directories);

            for (int i = 0; i < tokens.Count; i++)
                Driver(tokens, ref i);

            _asNeeded = true;
            _whole = _static = false;
            Library("c", implicitly: true);
            foreach (string path in Optional("ld-linux-x86-64.so.2", "libgcc.a", "libgcc_s.so.1"))
                AddFile(path);
        }

        private static void Split(string text, List<string> tokens)
        {
            var token = new StringBuilder();
            char quote = '\0';
            bool any = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quote != 0)
                {
                    if (c == quote)
                        quote = '\0';
                    else if (c == '\\' && quote == '"' && i + 1 < text.Length && text[i + 1] is '"' or '\\' or '$')
                        token.Append(text[++i]);
                    else
                        token.Append(c);
                }
                else if (c is '"' or '\'')
                {
                    quote = c;
                    any = true;
                }
                else if (c == '\\' && i + 1 < text.Length)
                {
                    token.Append(text[++i]);
                    any = true;
                }
                else if (char.IsWhiteSpace(c))
                {
                    if (any)
                        tokens.Add(token.ToString());
                    token.Clear();
                    any = false;
                }
                else
                {
                    token.Append(c);
                    any = true;
                }
            }
            if (quote != 0)
                throw new LinkRefusal($"незакрытая кавычка в аргументе компоновщика: {text}");
            if (any)
                tokens.Add(token.ToString());
        }

        private static string Next(List<string> tokens, ref int i) => i + 1 < tokens.Count ? tokens[++i] : throw new LinkRefusal($"у ключа {tokens[i]} нет значения");

        private void Driver(List<string> tokens, ref int i)
        {
            string token = tokens[i];
            switch (token)
            {
                case "-g" or "-pthread" or "-pie" or "-rdynamic" or "-s" or "-lc" or "-Wl,-lc":
                    return;
                case "-o":
                    Next(tokens, ref i);
                    return;
                case "-L":
                    i++;
                    return;
                case "-l":
                    Library(Next(tokens, ref i));
                    return;
                case "-Xlinker":
                    Linker([Next(tokens, ref i)]);
                    return;
                case "-u":
                    Undefined.Add(Next(tokens, ref i));
                    return;
                case "-z":
                    Linker(["-z", Next(tokens, ref i)]);
                    return;
                case "-shared" or "-static" or "-static-pie" or "-no-pie" or "-r" or "-nostdlib" or "-nostartfiles" or "-nodefaultlibs":
                    throw Unknown(token);
            }

            if (token.StartsWith("-Wl,", StringComparison.Ordinal))
                Linker(token[4..].Split(','));
            else if (token.StartsWith("-L", StringComparison.Ordinal) || token.StartsWith("-gz", StringComparison.Ordinal) || token.StartsWith("-O", StringComparison.Ordinal)
                || token.StartsWith("-fuse-ld=", StringComparison.Ordinal))
                return;
            else if (token.StartsWith("-l", StringComparison.Ordinal))
                Library(token[2..]);
            else if (token.StartsWith('-') || token.StartsWith('@'))
                throw Unknown(token);
            else
                AddFile(token);
        }

        private static LinkRefusal Unknown(string argument) => new($"аргумент компоновщика {argument} не поддержан прямой компоновкой; соберите эту программу штатным publish");

        private void Linker(string[] arguments)
        {
            for (int i = 0; i < arguments.Length; i++)
            {
                string argument = arguments[i];
                if (argument.Length == 0)
                    continue;
                string value = null;
                if (argument.StartsWith("--", StringComparison.Ordinal) && argument.IndexOf('=') is > 0 and var equals)
                {
                    value = argument[(equals + 1)..];
                    argument = argument[..equals];
                }
                string Value() => value ?? (++i < arguments.Length ? arguments[i] : throw new LinkRefusal($"у ключа {argument} нет значения"));

                switch (argument)
                {
                    case "-pie" or "--pie" or "--gc-sections" or "--eh-frame-hdr" or "--discard-all" or "-x" or "--export-dynamic" or "-E" or "--strip-debug" or "-S" or "--strip-all" or "-s"
                        or "--start-group" or "--end-group" or "-(" or "-)" or "--no-undefined" or "--fatal-warnings" or "--no-fatal-warnings" or "--warn-common" or "--enable-new-dtags"
                        or "-O0" or "-O1" or "-O2" or "--no-copy-dt-needed-entries" or "--demangle":
                        break;
                    case "--build-id" or "--hash-style" or "--icf":
                        break; // build-id есть всегда, таблица имён всегда GNU, одинаковый код не сливаем
                    case "--as-needed":
                        _asNeeded = true;
                        break;
                    case "--no-as-needed":
                        _asNeeded = false;
                        break;
                    case "--whole-archive":
                        _whole = true;
                        break;
                    case "--no-whole-archive":
                        _whole = false;
                        break;
                    case "-Bstatic" or "-dn" or "-non_shared":
                        _static = true;
                        break;
                    case "-Bdynamic" or "-dy" or "-call_shared":
                        _static = false;
                        break;
                    case "-u" or "--undefined" or "--require-defined":
                        Undefined.Add(Value());
                        break;
                    case "--export-dynamic-symbol":
                        Exported.Add(Value());
                        break;
                    case "-rpath" or "--rpath" or "-R":
                        RunPath.AddRange(Value().Split(':'));
                        Effective.Add("rpath " + string.Join(':', RunPath));
                        break;
                    case "--version-script":
                        string script = Value();
                        if (_exportsFile == null || Path.GetFullPath(script) != _exportsFile)
                            throw Unknown($"--version-script={script}");
                        break;
                    case "-l" or "--library":
                        Library(Value());
                        break;
                    case "-L" or "--library-path":
                        Value();
                        break;
                    case "-z":
                        string option = Value();
                        if (option.StartsWith("stack-size=", StringComparison.Ordinal))
                        {
                            string size = option["stack-size=".Length..];
                            StackSize = size.StartsWith("0x", StringComparison.Ordinal) ? Convert.ToUInt64(size[2..], 16) : ulong.Parse(size);
                            Effective.Add(option);
                        }
                        else if (option is not ("relro" or "now" or "noexecstack" or "defs" or "noseparate-code" or "separate-code"))
                        {
                            throw Unknown($"-z {option}");
                        }
                        break;
                    default:
                        if (argument.StartsWith("-l", StringComparison.Ordinal))
                            Library(argument[2..]);
                        else if (argument.StartsWith("-L", StringComparison.Ordinal))
                            throw Unknown($"-Wl,{argument} (пишите просто {argument})");
                        else if (!argument.StartsWith('-'))
                            AddFile(argument);
                        else
                            throw Unknown($"-Wl,{argument}");
                        break;
                }
            }
        }

        private IEnumerable<string> Optional(params string[] names)
        {
            foreach (string name in names)
            {
                string found = Find(name) ?? (name.StartsWith("libgcc", StringComparison.Ordinal) ? FindGcc(name) : null);
                if (found != null)
                    yield return found;
            }
        }

        private string Find(string file)
        {
            foreach (string directory in _directories)
            {
                string path = Path.Combine(directory, file);
                if (File.Exists(path))
                    return path;
            }
            return null;
        }

        /// <summary>Библиотеки компилятора лежат в папке его версии.</summary>
        private static string FindGcc(string file)
        {
            string best = null;
            int bestVersion = -1;
            foreach (string root in new[] { "/usr/lib/gcc/x86_64-linux-gnu", "/usr/lib/gcc/x86_64-redhat-linux", "/usr/lib64/gcc/x86_64-suse-linux", "/usr/lib/gcc/x86_64-pc-linux-gnu" })
            {
                if (!Directory.Exists(root))
                    continue;
                foreach (string directory in Directory.GetDirectories(root))
                {
                    string path = Path.Combine(directory, file);
                    if (int.TryParse(Path.GetFileName(directory).Split('.')[0], out int version) && version > bestVersion && File.Exists(path))
                        (best, bestVersion) = (path, version);
                }
            }
            return best;
        }

        private void Library(string name, bool implicitly = false)
        {
            string path;
            if (name.StartsWith(':'))
            {
                path = Find(name[1..]);
            }
            else
            {
                path = null;
                foreach (string directory in _directories)
                {
                    string shared = Path.Combine(directory, $"lib{name}.so"), archive = Path.Combine(directory, $"lib{name}.a");
                    path = !_static && File.Exists(shared) ? shared : File.Exists(archive) && !implicitly ? archive : null;
                    if (path != null)
                        break;
                }
                path ??= (_static ? null : FindGcc($"lib{name}.so")) ?? FindGcc($"lib{name}.a");
                // Без пакета разработки glibc есть только сами библиотеки.
                if (path == null && name is "c" or "m" && path == null)
                    path = Find($"lib{name}.so.6");
                if (path == null && Array.IndexOf(s_insideLibc, name) >= 0)
                    return;
            }
            AddFile(path ?? throw new LinkRefusal(implicitly ? "не найдена libc.so.6 (прямая компоновка работает только с glibc)" : $"не найдена библиотека -l{name}"));
        }

        private void AddFile(string path)
        {
            if (!File.Exists(path))
                throw new LinkRefusal($"нет файла {path}");
            path = Path.GetFullPath(path);
            byte[] data = File.ReadAllBytes(path);
            InputKind kind;
            if (ArchiveFile.IsArchive(data))
            {
                kind = InputKind.Archive;
            }
            else if (data.AsSpan().StartsWith("!<thin>\n"u8))
            {
                throw new LinkRefusal($"{path}: тонкий архив не поддержан");
            }
            else if (SharedLibrary.IsShared(data))
            {
                kind = InputKind.Shared;
            }
            else if (data.Length > 4 && data[0] == 0x7f && data[1] == 'E' || data.Length > 4 && data[0] is (byte)'B' or 0xde)
            {
                kind = InputKind.Object; // разбор сам назовёт биткод
            }
            else
            {
                Script(path, Encoding.UTF8.GetString(data));
                return;
            }

            if (kind != InputKind.Object && !_seen.Add(path))
                return;
            Inputs.Add(new LinkInput(path, kind, _asNeeded, _whole, data));
        }

        /// <summary>Сценарий вида GROUP ( libc.so.6 libc_nonshared.a AS_NEEDED ( ... ) ), которым дистрибутив подменяет libc.so.</summary>
        private void Script(string path, string text)
        {
            while (text.IndexOf("/*", StringComparison.Ordinal) is >= 0 and var start)
            {
                int end = text.IndexOf("*/", start, StringComparison.Ordinal);
                text = text[..start] + (end < 0 ? "" : text[(end + 2)..]);
            }
            string[] words = text.Replace("(", " ( ").Replace(")", " ) ").Replace(",", " ").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            bool before = _asNeeded;
            var nesting = new Stack<bool>();
            bool any = false;
            for (int i = 0; i < words.Length; i++)
            {
                switch (words[i])
                {
                    case "GROUP" or "INPUT" or "AS_NEEDED" when i + 1 < words.Length && words[i + 1] == "(":
                        nesting.Push(_asNeeded);
                        _asNeeded |= words[i] == "AS_NEEDED";
                        i++;
                        any = true;
                        break;
                    case "OUTPUT_FORMAT" when i + 1 < words.Length && words[i + 1] == "(":
                        i = Array.IndexOf(words, ")", i);
                        break;
                    case ")" when nesting.Count > 0:
                        _asNeeded = nesting.Pop();
                        break;
                    default:
                        if (nesting.Count == 0)
                            throw new LinkRefusal($"{path}: это сценарий компоновщика, он не поддержан");
                        if (words[i].StartsWith("-l", StringComparison.Ordinal))
                            Library(words[i][2..]);
                        else
                            AddFile(words[i].StartsWith('/') ? words[i] : File.Exists(Path.Combine(Path.GetDirectoryName(path), words[i])) ? Path.Combine(Path.GetDirectoryName(path), words[i])
                                : Find(words[i]) ?? throw new LinkRefusal($"{path}: не найден {words[i]}"));
                        break;
                }
            }
            if (!any)
                throw new LinkRefusal($"{path}: не объектный файл, не библиотека и не понятный сценарий компоновщика");
            _asNeeded = before;
        }

        /// <summary>Отпечаток всего, от чего зависит собственная часть программы.</summary>
        public FastHash Fingerprint()
        {
            var parts = new FastHash[Inputs.Count];
            System.Threading.Tasks.Parallel.For(0, parts.Length, i =>
            {
                parts[i] = FastHash.Create();
                parts[i].Add(Inputs[i].Path);
                parts[i].Add((ulong)Inputs[i].Kind | (Inputs[i].AsNeeded ? 16u : 0) | (Inputs[i].Whole ? 32u : 0));
                parts[i].Add(Inputs[i].Data.Span);
            });
            var hash = FastHash.Create();
            foreach (FastHash part in parts)
                hash.Add(part);
            foreach (List<string> list in new[] { Undefined, Exported, Effective })
            {
                hash.Add((ulong)list.Count);
                foreach (string item in list)
                    hash.Add(item);
            }
            return hash;
        }
    }
}
