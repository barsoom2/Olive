using System.IO;

namespace Olive;

/// <summary>
/// The files most recently opened or saved, newest first, kept between runs. The list is read
/// afresh each time so that several open windows don't overwrite one another's entries.
/// </summary>
public static class RecentFiles
{
    const int Kept = 10;

    static readonly string Store = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Olive", "recent.txt");

    public static List<string> Load()
    {
        try
        {
            return File.Exists(Store)
                ? [.. File.ReadAllLines(Store).Where(line => line.Length > 0).Take(Kept)]
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static void Add(string path) => Change(path, files => files.Insert(0, path));

    public static void Remove(string path) => Change(path, _ => { });

    static void Change(string path, Action<List<string>> change)
    {
        List<string> files = Load();
        files.RemoveAll(file => Same(file, path));
        change(files);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Store)!);
            File.WriteAllLines(Store, files.Take(Kept));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Forgetting a recent file is not worth interrupting the writer for.
        }
    }

    public static bool Same(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
