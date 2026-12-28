using Closed.Core.Playback;

namespace Closed.Windows.Playback;

/// <summary>ローカルに配置済みの <c>libmpv-2.dll</c> を安全に検出するヘルパー。</summary>
public static class LibMpvLocator
{
    public const string LibraryFileName = "libmpv-2.dll";

    public static bool IsSafeLibraryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        var trimmed = path.Trim();
        // UNC パス（\\server / //server）およびデバイスパス（\\?\ / \\.\）を拒否する。
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            return false;
        }
        // 相対トラバーサルセグメントを明示拒否する。
        var segments = trimmed.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".."))
        {
            return false;
        }
        if (!Path.IsPathRooted(trimmed))
        {
            return false;
        }
        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch
        {
            return false;
        }
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\')
        {
            return false;
        }
        return string.Equals(Path.GetExtension(full), ".dll", StringComparison.OrdinalIgnoreCase);
    }

    public static string? TryFindAvailableLibraryPath(
        string? customPath = null,
        string? baseDirectory = null,
        string? localAppData = null)
    {
        // 1. ユーザーが明示指定したパス
        if (!string.IsNullOrWhiteSpace(customPath) && IsUsableFile(customPath))
        {
            return Path.GetFullPath(customPath);
        }

        // 2. 公式自動導入先（%LOCALAPPDATA%\Closed\runtime）および PeerCast Nova ランタイムを優先し、
        //    EXE 同階層に置かれた未検証 DLL のプリロードリスクを抑える。
        var root = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(root))
        {
            string[] candidates =
            [
                Path.Combine(root, "Closed", "runtime", $"libmpv-{LibMpvRuntimeProvisioner.Version}-lgpl", LibraryFileName),
                Path.Combine(root, "Closed", "runtime", LibraryFileName),
                Path.Combine(root, "PeerCast Nova", "runtime", $"libmpv-{LibMpvRuntimeProvisioner.Version}-lgpl", LibraryFileName),
            ];
            foreach (var candidate in candidates)
            {
                if (IsUsableFile(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }

            // Closed および PeerCast Nova の別バージョンディレクトリも確認する。
            foreach (var runtimeRoot in new[]
                     {
                         Path.Combine(root, "Closed", "runtime"),
                         Path.Combine(root, "PeerCast Nova", "runtime"),
                     })
            {
                if (!Directory.Exists(runtimeRoot))
                {
                    continue;
                }
                foreach (var dir in Directory.EnumerateDirectories(runtimeRoot, "libmpv-*"))
                {
                    var dll = Path.Combine(dir, LibraryFileName);
                    if (IsUsableFile(dll))
                    {
                        return Path.GetFullPath(dll);
                    }
                }
            }
        }

        // 3. 最後のフォールバックとして EXE 同階層を確認
        var appDir = baseDirectory ?? AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(appDir))
        {
            var besideExe = Path.Combine(appDir, LibraryFileName);
            if (IsUsableFile(besideExe))
            {
                return Path.GetFullPath(besideExe);
            }
        }

        return null;
    }

    private static bool IsUsableFile(string path)
    {
        try
        {
            return IsSafeLibraryPath(path)
                && File.Exists(path)
                && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
        }
        catch
        {
            return false;
        }
    }
}
