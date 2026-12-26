using System.IO.MemoryMappedFiles;
using Microsoft.CodeAnalysis;

namespace Sfah.Worker;

/// <summary>
/// Метаданные сборки поверх отображённого в память файла, который сразу закрывается. Проверка без кэша держит по своей копии ссылок
/// на каждый начатый проект, и на решении из 260 проектов открытые файлы кончались у всей системы.
/// </summary>
internal sealed unsafe class MappedImage : IDisposable
{
    private readonly MemoryMappedViewAccessor _view;
    private readonly ModuleMetadata _module;

    public AssemblyMetadata Metadata { get; }

    private MappedImage(MemoryMappedViewAccessor view, long size)
    {
        _view = view;
        byte* start = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
        try
        {
            _module = ModuleMetadata.CreateFromImage((IntPtr)(start + view.PointerOffset), checked((int)size));
            if (_module.GetModuleNames().Length > 0)
                throw new NotSupportedException();
            Metadata = AssemblyMetadata.Create(_module);
        }
        catch
        {
            _module?.Dispose();
            Release();
            throw;
        }
    }

    /// <summary>null, если сборка из нескольких файлов или пустая: такие читает сам Roslyn.</summary>
    public static MappedImage? Open(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length == 0)
            return null;
        using var mapping = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        try
        {
            return new MappedImage(mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read), file.Length);
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        Metadata.Dispose();
        _module.Dispose();
        Release();
    }

    private void Release()
    {
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
    }
}
