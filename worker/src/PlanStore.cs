using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Sfah.Worker;

/// <summary>
/// Планы на диске и недавние планы в памяти. Проекты, списки файлов и правила выбора файлов лежат по хешу содержимого,
/// поэтому план после добавления файла занимает сотню килобайт, а не десятки мегабайт.
/// </summary>
internal sealed class PlanStore(string directory)
{
    // Проектов в памяти. Строки у них общие, и тысяча занимает несколько мегабайт.
    private const int MaxProjects = 4000;
    private const int MaxFileLists = 32;

    private readonly ConcurrentDictionary<string, PlannedProject> _projects = new();
    private readonly ConcurrentDictionary<string, PlanFiles> _files = new();
    // Пути к ссылкам повторяются в каждом проекте решения.
    private readonly ConcurrentDictionary<string, string> _strings = new(StringComparer.Ordinal);

    public ProjectPlan? LoadPlan(string key)
    {
        if (LoadStored(key) is not { } stored || LoadProjects(stored) is not { } projects)
            return null;
        // Следующий план обновляется от недавно нужного: старый план основной ветки важнее свежих планов чужих правок.
        try
        {
            var path = Path.Combine(directory, key + ".json");
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromSeconds(10))
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return new ProjectPlan { Projects = projects, Errors = stored.Errors };
    }

    /// <summary>Недавно нужные планы решения без ошибок MSBuild, начиная с последнего.</summary>
    public IEnumerable<StoredPlan> Recent(string family, int count)
    {
        if (!Directory.Exists(directory))
            return [];
        return new DirectoryInfo(directory).EnumerateFiles(family + "-*.json").OrderByDescending(file => file.LastWriteTimeUtc)
            .Select(file => LoadStored(Path.GetFileNameWithoutExtension(file.Name))).OfType<StoredPlan>()
            .Where(plan => plan.Errors.Length == 0).DistinctBy(plan => plan.Files).Take(count);
    }

    public PlanFiles? LoadFiles(string hash)
    {
        if (_files.TryGetValue(hash, out var known))
            return known;
        if (Read(hash) is not { } content)
            return null;
        try
        {
            return Remember(_files, MaxFileLists, hash, PlanFiles.Read(content));
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    public PlanState? LoadState(StoredPlan stored)
    {
        var inputs = new ProjectInputs?[stored.Projects.Length];
        Parallel.For(0, inputs.Length, i => inputs[i] = Parse(stored.Projects[i].Inputs, InputsJson.Default.ProjectInputs));
        return LoadProjects(stored) is { } projects && LoadFiles(stored.Files) is { } files && inputs.All(i => i is not null)
            ? new PlanState(projects, inputs!, files, stored.Errors)
            : null;
    }

    public void Save(PlanState state, string[] keys)
    {
        Directory.CreateDirectory(directory);
        var projects = new StoredProject[state.Projects.Length];
        Parallel.For(0, projects.Length, i =>
        {
            var plan = Write(JsonSerializer.SerializeToUtf8Bytes(state.Projects[i], PlanJson.Default.PlannedProject));
            Remember(_projects, MaxProjects, plan, Shared(state.Projects[i]));
            projects[i] = new StoredProject(plan, Write(JsonSerializer.SerializeToUtf8Bytes(state.Inputs[i], InputsJson.Default.ProjectInputs)));
        });
        var files = Write(state.Files.Write());
        Remember(_files, MaxFileLists, files, state.Files);
        // План появляется последним: всё, на что он ссылается, уже на месте.
        var content = JsonSerializer.SerializeToUtf8Bytes(new StoredPlan(projects, files, state.Errors), PlanJson.Default.StoredPlan);
        foreach (var key in keys)
            Publish(Path.Combine(directory, key + ".json"), content);
    }

    private StoredPlan? LoadStored(string key)
    {
        try
        {
            var path = Path.Combine(directory, key + ".json");
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), PlanJson.Default.StoredPlan) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private PlannedProject[]? LoadProjects(StoredPlan stored)
    {
        var projects = new PlannedProject?[stored.Projects.Length];
        Parallel.For(0, projects.Length, i =>
        {
            var hash = stored.Projects[i].Plan;
            if (_projects.TryGetValue(hash, out var known))
                projects[i] = known;
            else if (Parse(hash, PlanJson.Default.PlannedProject) is { } project)
                projects[i] = Remember(_projects, MaxProjects, hash, Shared(project));
        });
        return projects.OfType<PlannedProject>().ToArray() is var known && known.Length == projects.Length ? known : null;
    }

    private PlannedProject Shared(PlannedProject project)
    {
        if (_strings.Count > 100_000)
            _strings.Clear();
        return project with { Args = [.. project.Args.Select(arg => _strings.GetOrAdd(arg, arg))] };
    }

    private static T Remember<T>(ConcurrentDictionary<string, T> cache, int limit, string key, T value)
    {
        if (cache.Count >= limit)
            cache.Clear();
        return cache[key] = value;
    }

    private T? Parse<T>(string hash, JsonTypeInfo<T> type) where T : class
    {
        try
        {
            return Read(hash) is { } content ? JsonSerializer.Deserialize(content, type) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string PartPath(string hash) => Path.Combine(directory, hash + ".part");

    private byte[]? Read(string hash)
    {
        try
        {
            return File.Exists(PartPath(hash)) ? File.ReadAllBytes(PartPath(hash)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string Write(byte[] content)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(content))[..40];
        if (!File.Exists(PartPath(hash)))
            Publish(PartPath(hash), content);
        return hash;
    }

    private static void Publish(string path, byte[] content)
    {
        var partial = $"{path}.{Guid.NewGuid():N}";
        File.WriteAllBytes(partial, content);
        File.Move(partial, path, overwrite: true);
    }
}
