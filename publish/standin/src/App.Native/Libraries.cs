using System.Runtime.InteropServices;

namespace App.Native;

/// <summary>Calls into the three libraries.</summary>
public static partial class Libraries
{
    [LibraryImport("apphash", StringMarshalling = StringMarshalling.Utf8)]
    private static partial uint app_hash(string text);

    [LibraryImport("appwave")]
    private static partial double app_wave(int step);

    [LibraryImport("apptext", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int app_words(string text);

    /// <summary>One answer of each.</summary>
    public static string Check() => $"{app_hash("stand-in")} {app_wave(3):0.000} {app_words("three short words")}";
}
