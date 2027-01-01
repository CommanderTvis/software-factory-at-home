#!/usr/bin/env dotnet
// Проверяет, что каждый внешний символ, который импортируют пакеты среды выполнения .NET для macOS (arm64 и x64),
// разобран в engine/trace/macos-symbols.tsv, а каждый символ с решением intercept действительно перехвачен в engine/trace/src/macos.rs.
//
//   mise run trace:check              проверить пакеты и macos.rs
//   mise run trace:check -- --planted убедиться, что проверка ловит неучтённый символ и пропущенный перехват
#:include ../../scripts/lib/Packages.cs

using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

return Host.Script(() => TraceCheck.Run(args));

internal static class TraceCheck
{
    private sealed record Pack(string Name, string Version, string Arch, string Sha512);

    // Пакеты среды выполнения .NET 10 и 11 для macOS: CoreCLR, NativeAOT, apphost/singlefilehost и ilc.
    private static readonly Pack[] Packs =
    [
        new("microsoft.netcore.app.runtime.osx-arm64", "10.0.15", "arm64", "UDRfvR+u0bf/7cn/gbFxOG+2Py6pAGXHBK4p//mrEGJopfTQ6cohTPL7LCcXdyaaOSMw0ggYfUwKh5EyjzTQmg=="),
        new("microsoft.netcore.app.runtime.osx-x64", "10.0.15", "x64", "9C7IqzWTJkodw5bK4G+3XGCkwDeaTkG/sB5eNoFeOE5CdUDr40M+wykO5JcMr6iHaX1ilVoHxj6u6bRJAL7jTQ=="),
        new("microsoft.netcore.app.runtime.osx-arm64", "11.0.0", "arm64", "9T8ZXN3SkJm44FH8jTmnLzA0mko1En59lwP44/+EYFRE3XicwNA+jmMD/69YOHhRl7IU/AH58wtbCuBjVERKNQ=="),
        new("microsoft.netcore.app.runtime.osx-x64", "11.0.0", "x64", "q4K/FhMiozgVKxkxPeEb6TkotvLLEPdWXq+eZdDLlrqqVI5mkxI74dzlZEEvgxQTlXU83m1RRhqLZXkv0d1tgA=="),
        new("microsoft.netcore.app.runtime.nativeaot.osx-arm64", "10.0.15", "arm64", "baNkHis40XEh2XEdOPTJtqX/yHntmsBm7QSNTvYIObuaKlXsJmF06nBVOM3E8iNpRHpQwregEOQFCsjZQhM22w=="),
        new("microsoft.netcore.app.runtime.nativeaot.osx-x64", "10.0.15", "x64", "Rqi9sp3stYmKVVev5f4F7WWX/AknkNQsQmPOJ10mA43934PCXrObkiT4xGmlRBQaoAv/9LEx99NDXENKpMlgqQ=="),
        new("microsoft.netcore.app.runtime.nativeaot.osx-arm64", "11.0.0", "arm64", "m+K+2uqcmGRUYCLuy3yhbPAEaggNQAn8nrYogADqf1MtnosytxLihutOeMZ5zSSSjvs9VhEyrbnfH5/VdAkcRQ=="),
        new("microsoft.netcore.app.runtime.nativeaot.osx-x64", "11.0.0", "x64", "MxG82z6ujq56k7s/doOp+/4XDQ6fIAwkeo3HDAcFXtIXwMViEgu0Wo/iGwiw0MZueNNlXHNFYgAJHXmx0KHfKA=="),
        new("microsoft.netcore.app.host.osx-arm64", "10.0.15", "arm64", "J8TsmON3LmqJhoazQ3ru6DcD3XMOvVT2uMCDRjoDYwIbgFOgTyJKDffJwUMhOJ9TA+UGvrXBMF08og/yC5BCgQ=="),
        new("microsoft.netcore.app.host.osx-x64", "10.0.15", "x64", "n9c7GRq+Zv91X8FMul/ZG+jlI/sN7ibL2S3DREQPeR9X54NOHZTWxY2tJX8Ik6Vc9sYTNAhsazFQVbhXyK+W9Q=="),
        new("microsoft.netcore.app.host.osx-arm64", "11.0.0", "arm64", "kPhRg+jIzNe2EktJ+SaJ9pxAG3yxx0CiFjfPJMdhsbOv0ulhVBw6YLXN87LSjxX8KijJPJC64lYEcj87BPi7yg=="),
        new("microsoft.netcore.app.host.osx-x64", "11.0.0", "x64", "ii0Rt6Vp8ZGrb6CdVU9BrSCWEB2AQzV51zvXS/PRVzS8Te2NcQ2WV7LFv/hn3mn9Oz3mLqnLLEK4pWX4LVWU/w=="),
        new("runtime.osx-arm64.microsoft.dotnet.ilcompiler", "10.0.15", "arm64", "OZd0v8M+UrTCS9Ly2rz5uebluA12p+i52jmPzb8w9Wed9FnQKVBf3Pbv1PdxP4BbAffoD/PJhekRYa22rUX9Cg=="),
        new("runtime.osx-x64.microsoft.dotnet.ilcompiler", "10.0.15", "x64", "BJzXfF/BPPqhLRyV7CAaIgLJKSSFT21Q1fTGf7KxvtzdN5Q4EOfWBSCVlSUoLEJthPiUje7fIjvUbwM6CZ0wBA=="),
        new("runtime.osx-arm64.microsoft.dotnet.ilcompiler", "11.0.0", "arm64", "jmd5E/MpDgZQHNuILvPzZWwmoO0B1ZpzFO0UZkOX4kwvOVZtFV6QKD8WRrNU/kc3KS8kIMEgsl6cdfUUyT6OTg=="),
        new("runtime.osx-x64.microsoft.dotnet.ilcompiler", "11.0.0", "x64", "xJzsd0RejwW0QS3eeHdE7DOg0r9gChvOUdURR/2RgL5DTdr5EJv8mYnHsiKQ7RGI+oxy0zsvcJhoCkOOP7TDyQ=="),
    ];

    public static void Run(string[] arguments)
    {
        var planted = arguments.Contains("--planted", StringComparer.Ordinal);
        var dump = arguments.Contains("--dump-symbols", StringComparer.Ordinal);

        CheckInstalledSdks();

        var manifestPath = Host.At("engine/trace/macos-symbols.tsv");
        var macosPath = Host.At("engine/trace/src/macos.rs");
        var decisions = ReadManifest(manifestPath);
        var interposed = ReadInterposed(File.ReadAllText(macosPath));
        var imports = ReadPackImports();

        if (dump)
        {
            foreach (var (arch, map) in imports)
                foreach (var (sym, owners) in map)
                    Console.WriteLine($"{arch}\t{sym}\t{string.Join(", ", owners)}");
            return;
        }

        Verify(imports, decisions, interposed);

        if (planted)
        {
            RunPlantedChecks(imports, decisions, interposed);
            Console.WriteLine("ok: planted checks caught both an undecided symbol and a missing interposition");
            return;
        }

        var armIntercepted = imports["arm64"].Keys.Count(s => decisions[s].Decision == "intercept");
        var armIgnored = imports["arm64"].Keys.Count - armIntercepted;
        var x64Intercepted = imports["x64"].Keys.Count(s => decisions[s].Decision == "intercept");
        var x64Ignored = imports["x64"].Keys.Count - x64Intercepted;
        Console.WriteLine($"ok: {Packs.Length} macOS runtime packs checked against engine/trace/src/macos.rs (arm64: {armIntercepted} intercepted, {armIgnored} ignored; x64: {x64Intercepted} intercepted, {x64Ignored} ignored; total interposed: arm64={interposed["arm64"].Count}, x64={interposed["x64"].Count})");
    }

    /// <summary>Если в mise.toml обновили SDK .NET, его версия среды выполнения тоже должна быть в списке Packs.</summary>
    private static void CheckInstalledSdks()
    {
        var knownVersions = Packs.Select(p => p.Version).ToHashSet(StringComparer.Ordinal);
        var output = Host.Output("dotnet", "--list-sdks");
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var open = line.IndexOf('[');
            var close = line.LastIndexOf(']');
            if (open <= 0 || close <= open)
                continue;
            var sdkVersion = line[..open].Trim();
            var major = int.TryParse(sdkVersion.Split('.')[0], out var m) ? m : 0;
            if (major < 10)
                continue;
            var propsPath = Path.Combine(line[(open + 1)..close], sdkVersion, "Microsoft.NETCoreSdk.BundledVersions.props");
            if (!File.Exists(propsPath))
                continue;
            var doc = XDocument.Load(propsPath);
            var runtimeVersion = doc.Descendants("KnownFrameworkReference")
                .FirstOrDefault(e => (string?)e.Attribute("Include") == "Microsoft.NETCore.App" && (string?)e.Attribute("TargetFramework") == $"net{major}.0")
                ?.Attribute("LatestRuntimeFrameworkVersion")?.Value;
            if (runtimeVersion is not null && !knownVersions.Contains(runtimeVersion))
                throw new Refusal($"SDK {sdkVersion} uses Microsoft.NETCore.App {runtimeVersion}, which is not listed in engine/trace/check.cs");
        }
    }

    private static Dictionary<string, (string Decision, string Reason)> ReadManifest(string path)
    {
        if (!File.Exists(path))
            throw new Refusal($"missing manifest {path}");
        var map = new Dictionary<string, (string Decision, string Reason)>(StringComparer.Ordinal);
        var lineNo = 0;
        foreach (var raw in File.ReadLines(path))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var parts = line.Split('\t');
            if (parts.Length < 3 || parts[1] is not ("intercept" or "ignore"))
                throw new Refusal($"{path}:{lineNo}: expected 'symbol\\tintercept|ignore\\treason'");
            if (!map.TryAdd(parts[0], (parts[1], parts[2])))
                throw new Refusal($"{path}:{lineNo}: duplicate symbol '{parts[0]}'");
        }
        return map;
    }

    private static Dictionary<string, SortedDictionary<string, SortedSet<string>>> ReadPackImports()
    {
        var result = new Dictionary<string, SortedDictionary<string, SortedSet<string>>>(StringComparer.Ordinal)
        {
            ["arm64"] = new(StringComparer.Ordinal),
            ["x64"] = new(StringComparer.Ordinal),
        };

        foreach (var pack in Packs)
        {
            var dir = Packages.Fetch("artifacts/trace-check", pack.Name, pack.Version, pack.Sha512, IsNativeCandidate);
            var defined = new HashSet<string>(StringComparer.Ordinal);
            var undefByFile = new List<(string File, HashSet<string> Undefined)>();
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal))
            {
                var bytes = File.ReadAllBytes(file);
                if (!MachO.IsMachOOrArchive(bytes))
                    continue;
                var (def, undef) = MachO.ReadSymbols(bytes);
                defined.UnionWith(def);
                undefByFile.Add((Path.GetFileName(file), undef));
            }

            var archMap = result[pack.Arch];
            foreach (var (fileName, undef) in undefByFile)
            {
                foreach (var sym in undef)
                {
                    if (defined.Contains(sym) || IsNonSystemRuntimeSymbol(sym))
                        continue;
                    if (!archMap.TryGetValue(sym, out var owners))
                        archMap[sym] = owners = new(StringComparer.Ordinal);
                    owners.Add($"{pack.Name}.{pack.Version}:{fileName}");
                }
            }
        }
        return result;
    }

    private static bool IsNativeCandidate(string entryPath)
    {
        var ext = Path.GetExtension(entryPath);
        return !ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".xml", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".h", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".txt", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".nuspec", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".props", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".targets", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".exports", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".sym", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Отсеивает только заведомо несистемные символы: Swift, C++, Objective-C, NativeAOT-runtime и интринсики компилятора.</summary>
    private static bool IsNonSystemRuntimeSymbol(string s)
    {
        if (s.StartsWith("$s", StringComparison.Ordinal)
            || s.StartsWith("_Z", StringComparison.Ordinal)
            || s.StartsWith("Z", StringComparison.Ordinal)
            || s.StartsWith("OBJC_", StringComparison.Ordinal)
            || s.StartsWith("objc_", StringComparison.Ordinal)
            || s.StartsWith("swift_", StringComparison.Ordinal)
            || s.StartsWith("_swift_", StringComparison.Ordinal)
            || s.StartsWith("__cxa_", StringComparison.Ordinal)
            || s.StartsWith("__gxx_", StringComparison.Ordinal)
            || s.StartsWith("_Unwind_", StringComparison.Ordinal)
            || s.StartsWith("__Unwind_", StringComparison.Ordinal)
            || s.StartsWith("_Block_", StringComparison.Ordinal)
            || s.StartsWith("_NSConcrete", StringComparison.Ordinal)
            || s.StartsWith("__objc_", StringComparison.Ordinal)
            || s.StartsWith("Rh", StringComparison.Ordinal)
            || s.StartsWith("__managed__", StringComparison.Ordinal)
            || s.StartsWith("section$", StringComparison.Ordinal)
            || s.StartsWith("g_compiler", StringComparison.Ordinal)
            || s.StartsWith("g_required", StringComparison.Ordinal)
            || s.StartsWith("__chkstk", StringComparison.Ordinal)
            || s.StartsWith("___chkstk", StringComparison.Ordinal)
            || s.StartsWith("__stack_chk", StringComparison.Ordinal)
            || s.StartsWith("_tlv_", StringComparison.Ordinal)
            || s.StartsWith("__aarch64_", StringComparison.Ordinal)
            || s.StartsWith("__arm_", StringComparison.Ordinal)
            || s.StartsWith("__sincos", StringComparison.Ordinal))
            return true;

        return s is "AppendExceptionStackFrame"
            or "DotNetManagedContractDescriptor"
            or "GetRuntimeException"
            or "GetSystemArrayEEType"
            or "InitializeModules"
            or "ObjectiveCMarshalGetIsTrackedReferenceCallback"
            or "ObjectiveCMarshalGetOnEnteredFinalizerQueueCallback"
            or "ObjectiveCMarshalGetUnhandledExceptionPropagationHandler"
            or "ObjectiveCMarshalTryGetTaggedMemory"
            or "OnFirstChanceException"
            or "OnUnhandledException"
            or "ProcessFinalizers"
            or "ResolveDispatch"
            or "RuntimeFailFast"
            or "ThreadEntryPoint"
            or "NDR_record"
            or "__CFConstantStringClassReference"
            or "__dso_handle"
            or "__bzero"
            or "__clear_cache"
            or "__memcpy_chk"
            or "__memset_chk"
            or "__snprintf_chk"
            or "__darwin_check_fd_set_overflow"
            or "dyld_stub_binder";
    }

    /// <summary>Разбирает engine/trace/src/macos.rs и возвращает точные имена символов macOS в __DATA,__interpose для arm64 и x64.</summary>
    private static Dictionary<string, HashSet<string>> ReadInterposed(string source)
    {
        // Отображения крейта libc на macOS (libc 0.2 src/unix/mod.rs, src/unix/bsd/mod.rs, src/unix/bsd/apple/mod.rs).
        var libcArm64 = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["realpath"] = "realpath$DARWIN_EXTSN",
        };
        var libcX64 = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["realpath"] = "realpath$DARWIN_EXTSN",
            ["stat"] = "stat$INODE64",
            ["lstat"] = "lstat$INODE64",
            ["fstatat"] = "fstatat$INODE64",
            ["statfs"] = "statfs$INODE64",
            ["opendir"] = "opendir$INODE64",
            ["fdopendir"] = "fdopendir$INODE64",
            ["glob"] = "glob$INODE64",
        };

        // 1. Разбираем mod other: имена функций и их #[link_name] / #[cfg_attr] / #[cfg].
        var otherArm64 = new Dictionary<string, string>(StringComparer.Ordinal);
        var otherX64 = new Dictionary<string, string>(StringComparer.Ordinal);
        var modStart = source.IndexOf("mod other {", StringComparison.Ordinal);
        if (modStart < 0)
            throw new Refusal("could not find 'mod other {' in engine/trace/src/macos.rs");
        var modBody = ExtractBraced(source, modStart + "mod other ".Length);

        var pendingLinkName = (string?)null;
        var pendingX64LinkName = (string?)null;
        var pendingX64Only = false;
        foreach (var raw in modBody.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                continue;
            if (Regex.Match(line, @"^#\[link_name\s*=\s*""([^""]+)""\]$") is { Success: true } mLink)
            {
                pendingLinkName = mLink.Groups[1].Value;
                continue;
            }
            if (Regex.Match(line, @"^#\[cfg_attr\(target_arch\s*=\s*""x86_64"",\s*link_name\s*=\s*""([^""]+)""\)\]$") is { Success: true } mCfgLink)
            {
                pendingX64LinkName = mCfgLink.Groups[1].Value;
                continue;
            }
            if (Regex.IsMatch(line, @"^#\[cfg\(target_arch\s*=\s*""x86_64""\)\]$"))
            {
                pendingX64Only = true;
                continue;
            }
            if (Regex.Match(line, @"^pub fn\s+([a-zA-Z0-9_]+)\s*\(") is { Success: true } mFn)
            {
                var rustName = mFn.Groups[1].Value;
                if (!pendingX64Only)
                    otherArm64[rustName] = pendingLinkName ?? rustName;
                otherX64[rustName] = pendingX64LinkName ?? pendingLinkName ?? rustName;
                pendingLinkName = null;
                pendingX64LinkName = null;
                pendingX64Only = false;
            }
        }

        // 2. Разбираем все блоки follow! { ... } и replace! { ... } (с учётом #[cfg(target_arch = "x86_64")]).
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["arm64"] = new(StringComparer.Ordinal),
            ["x64"] = new(StringComparer.Ordinal),
        };

        foreach (Match m in Regex.Matches(source, @"(?<cfg>#\[cfg\(target_arch\s*=\s*""x86_64""\)\]\s*)?(?<kind>follow|replace)!\s*\{"))
        {
            var x64Only = m.Groups["cfg"].Success;
            var body = ExtractBraced(source, m.Index + m.Length - 1);
            var pattern = m.Groups["kind"].Value == "follow"
                ? @"fn\s+[a-zA-Z0-9_]+\s*=\s*(?<ns>libc|other)::(?<fn>[a-zA-Z0-9_]+)\s*,"
                : @"(?<ns>libc|other)::(?<fn>[a-zA-Z0-9_]+)\s*=>";
            foreach (Match item in Regex.Matches(body, pattern))
            {
                var ns = item.Groups["ns"].Value;
                var fn = item.Groups["fn"].Value;
                if (!x64Only)
                    result["arm64"].Add(Resolve(ns, fn, libcArm64, otherArm64, "arm64"));
                result["x64"].Add(Resolve(ns, fn, libcX64, otherX64, "x64"));
            }
        }

        return result;

        static string Resolve(string ns, string fn, Dictionary<string, string> libcMap, Dictionary<string, string> otherMap, string arch) => ns switch
        {
            "libc" => libcMap.GetValueOrDefault(fn, fn),
            "other" => otherMap.TryGetValue(fn, out var sym) ? sym : throw new Refusal($"other::{fn} not declared for {arch} in macos.rs"),
            _ => throw new Refusal($"unexpected namespace {ns}"),
        };
    }

    private static string ExtractBraced(string text, int openBrace)
    {
        var depth = 0;
        for (var i = openBrace; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return text[(openBrace + 1)..i];
            }
        }
        throw new Refusal("unclosed brace in engine/trace/src/macos.rs");
    }

    private static void Verify(
        Dictionary<string, SortedDictionary<string, SortedSet<string>>> imports,
        Dictionary<string, (string Decision, string Reason)> decisions,
        Dictionary<string, HashSet<string>> interposed)
    {
        var problems = new List<string>();

        foreach (var arch in new[] { "arm64", "x64" })
        {
            foreach (var (sym, owners) in imports[arch])
            {
                if (!decisions.TryGetValue(sym, out var entry))
                {
                    problems.Add($"undecided symbol ({arch}): {sym}  [imported by: {string.Join(", ", owners.Take(4))}]");
                    continue;
                }
                if (entry.Decision == "intercept" && !interposed[arch].Contains(sym))
                    problems.Add($"missing interposition ({arch}): {sym} is marked 'intercept' in macos-symbols.tsv but not interposed by engine/trace/src/macos.rs");
            }
        }

        // Проверяем также, что ни один символ с решением intercept в таблице не потерян в macos.rs.
        foreach (var (sym, (decision, _)) in decisions)
        {
            if (decision != "intercept")
                continue;
            var isInode64 = sym.Contains("$INODE64", StringComparison.Ordinal);
            if (!isInode64 && !interposed["arm64"].Contains(sym))
                problems.Add($"manifest entry '{sym}' marked intercept is missing from macos.rs (arm64)");
            if (!interposed["x64"].Contains(sym))
                problems.Add($"manifest entry '{sym}' marked intercept is missing from macos.rs (x64)");
        }

        if (problems.Count > 0)
        {
            foreach (var line in problems.Take(50))
                Console.Error.WriteLine("FAIL: " + line);
            if (problems.Count > 50)
                Console.Error.WriteLine($"... and {problems.Count - 50} more");
            throw new Refusal($"macOS tracer symbol check failed with {problems.Count} issue(s); update engine/trace/src/macos.rs and engine/trace/macos-symbols.tsv");
        }
    }

    private static void RunPlantedChecks(
        Dictionary<string, SortedDictionary<string, SortedSet<string>>> imports,
        Dictionary<string, (string Decision, string Reason)> decisions,
        Dictionary<string, HashSet<string>> interposed)
    {
        // 1. Подброшенный неизвестный файловый символ в пакете среды выполнения обязан уронить проверку.
        var plantedImports = new Dictionary<string, SortedDictionary<string, SortedSet<string>>>(StringComparer.Ordinal)
        {
            ["arm64"] = new(imports["arm64"], StringComparer.Ordinal)
            {
                ["openat2_planted_test"] = new(StringComparer.Ordinal) { "planted.pack:libSystem.Native.dylib" },
            },
            ["x64"] = new(imports["x64"], StringComparer.Ordinal),
        };
        ExpectFailure(() => Verify(plantedImports, decisions, interposed), "undecided planted symbol");

        // 2. Удалённый из macos.rs перехват open$NOCANCEL обязан уронить проверку.
        var plantedInterposed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["arm64"] = new(interposed["arm64"].Where(s => s != "open$NOCANCEL"), StringComparer.Ordinal),
            ["x64"] = new(interposed["x64"], StringComparer.Ordinal),
        };
        ExpectFailure(() => Verify(imports, decisions, plantedInterposed), "missing open$NOCANCEL interposition");
    }

    private static void ExpectFailure(Action action, string label)
    {
        try
        {
            action();
        }
        catch (Refusal)
        {
            return;
        }
        throw new Refusal($"planted check did not fail for: {label}");
    }
}

/// <summary>Чтение таблицы символов Mach-O (thin и fat) и BSD-архивов .a без внешних утилит.</summary>
internal static class MachO
{
    private static ReadOnlySpan<byte> ArMagic => "!<arch>\n"u8;

    public static bool IsMachOOrArchive(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4)
            return false;
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (magic is 0xfeedfacf or 0xfeedface or 0xcffaedfe or 0xcefaedfe or 0xbebafeca or 0xcafebabe or 0xbfbafeca or 0xcafebabf)
            return true;
        return bytes.Length >= 8 && bytes[..8].SequenceEqual(ArMagic);
    }

    public static (HashSet<string> Defined, HashSet<string> Undefined) ReadSymbols(ReadOnlySpan<byte> bytes)
    {
        var defined = new HashSet<string>(StringComparer.Ordinal);
        var undefined = new HashSet<string>(StringComparer.Ordinal);
        Collect(bytes, defined, undefined);
        return (defined, undefined);
    }

    private static void Collect(ReadOnlySpan<byte> bytes, HashSet<string> defined, HashSet<string> undefined)
    {
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(ArMagic))
        {
            CollectArchive(bytes, defined, undefined);
            return;
        }
        if (bytes.Length < 8)
            return;
        var magicBe = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        if (magicBe is 0xcafebabe or 0xcafebabf)
        {
            CollectFat(bytes, magicBe == 0xcafebabf, defined, undefined);
            return;
        }
        var magicLe = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (magicLe is 0xfeedfacf or 0xfeedface)
            CollectThin(bytes, magicLe == 0xfeedfacf, defined, undefined);
    }

    private static void CollectArchive(ReadOnlySpan<byte> bytes, HashSet<string> defined, HashSet<string> undefined)
    {
        var pos = 8;
        while (pos + 60 <= bytes.Length)
        {
            var nameField = Encoding.ASCII.GetString(bytes.Slice(pos, 16)).TrimEnd();
            var sizeStr = Encoding.ASCII.GetString(bytes.Slice(pos + 48, 10)).Trim();
            if (!int.TryParse(sizeStr, out var size) || size < 0)
                break;
            var dataStart = pos + 60;
            if (dataStart + size > bytes.Length)
                break;
            var member = bytes.Slice(dataStart, size);
            var memberName = nameField;
            if (nameField.StartsWith("#1/", StringComparison.Ordinal) && int.TryParse(nameField[3..], out var extLen) && extLen <= member.Length)
            {
                memberName = Encoding.ASCII.GetString(member[..extLen]).TrimEnd('\0');
                member = member[extLen..];
            }
            if (!memberName.StartsWith("__.SYMDEF", StringComparison.Ordinal) && memberName != "/" && memberName != "//")
                Collect(member, defined, undefined);
            pos = dataStart + size;
            if ((pos & 1) != 0)
                pos++;
        }
    }

    private static void CollectFat(ReadOnlySpan<byte> bytes, bool is64, HashSet<string> defined, HashSet<string> undefined)
    {
        var count = BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]);
        var entrySize = is64 ? 32 : 20;
        for (uint i = 0; i < count; i++)
        {
            var off = 8 + (int)i * entrySize;
            if (off + entrySize > bytes.Length)
                break;
            var sliceOff = is64 ? (long)BinaryPrimitives.ReadUInt64BigEndian(bytes[(off + 8)..]) : BinaryPrimitives.ReadUInt32BigEndian(bytes[(off + 8)..]);
            var sliceSize = is64 ? (long)BinaryPrimitives.ReadUInt64BigEndian(bytes[(off + 16)..]) : BinaryPrimitives.ReadUInt32BigEndian(bytes[(off + 12)..]);
            if (sliceOff >= 0 && sliceSize > 0 && sliceOff + sliceSize <= bytes.Length)
                Collect(bytes.Slice((int)sliceOff, (int)sliceSize), defined, undefined);
        }
    }

    private static void CollectThin(ReadOnlySpan<byte> bytes, bool is64, HashSet<string> defined, HashSet<string> undefined)
    {
        var headerSize = is64 ? 32 : 28;
        if (bytes.Length < headerSize)
            return;
        var ncmds = BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]);
        var pos = headerSize;
        for (uint i = 0; i < ncmds; i++)
        {
            if (pos + 8 > bytes.Length)
                break;
            var cmd = BinaryPrimitives.ReadUInt32LittleEndian(bytes[pos..]);
            var cmdSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(pos + 4)..]);
            if (cmdSize < 8 || pos + cmdSize > bytes.Length)
                break;
            if (cmd == 0x2 && cmdSize >= 24) // LC_SYMTAB
            {
                var symoff = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(pos + 8)..]);
                var nsyms = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(pos + 12)..]);
                var stroff = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(pos + 16)..]);
                var strsize = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(pos + 20)..]);
                var entrySize = is64 ? 16 : 12;
                if ((long)symoff + (long)nsyms * entrySize <= bytes.Length && (long)stroff + strsize <= bytes.Length)
                {
                    var strtab = bytes.Slice((int)stroff, (int)strsize);
                    for (uint s = 0; s < nsyms; s++)
                    {
                        var e = (int)symoff + (int)s * entrySize;
                        var strx = BinaryPrimitives.ReadUInt32LittleEndian(bytes[e..]);
                        var ntype = bytes[e + 4];
                        if ((ntype & 0xe0) != 0) // N_STAB
                            continue;
                        if (strx == 0 || strx >= strtab.Length)
                            continue;
                        var tail = strtab[(int)strx..];
                        var nul = tail.IndexOf((byte)0);
                        if (nul <= 0)
                            continue;
                        var name = Encoding.UTF8.GetString(tail[..nul]);
                        if (name.StartsWith('_'))
                            name = name[1..];
                        var kind = ntype & 0x0e;
                        var isExt = (ntype & 0x01) != 0;
                        var value = is64 ? BinaryPrimitives.ReadUInt64LittleEndian(bytes[(e + 8)..]) : BinaryPrimitives.ReadUInt32LittleEndian(bytes[(e + 8)..]);
                        if (kind == 0x00) // N_UNDF
                        {
                            if (isExt && value == 0)
                                undefined.Add(name);
                        }
                        else
                        {
                            defined.Add(name);
                        }
                    }
                }
            }
            pos += (int)cmdSize;
        }
    }
}
