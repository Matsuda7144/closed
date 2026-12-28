using System.Runtime.InteropServices;
using System.Text;
using Closed.Core.Settings;

namespace Closed.Windows.Settings;

/// <summary>
/// Windows DPAPI（現在ユーザー限定）を用いてストリームキー等の機密文字列を暗号化・復号するヘルパー。
/// 追加 NuGet パッケージを必要としない。
/// </summary>
public static unsafe class WindowsSecretProtector
{
    private const uint CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("closed.windows.streamkey.v1");

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint CbData;
        public byte* PbData;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint hMem);

    public static string? ProtectToBase64(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            return null;
        }
        try
        {
            var plainBytes = Encoding.UTF8.GetBytes(plainText);
            fixed (byte* inPtr = plainBytes)
            fixed (byte* entPtr = Entropy)
            {
                var inBlob = new DataBlob { CbData = (uint)plainBytes.Length, PbData = inPtr };
                var entBlob = new DataBlob { CbData = (uint)Entropy.Length, PbData = entPtr };
                if (!CryptProtectData(ref inBlob, null, ref entBlob, 0, 0, CryptProtectUiForbidden, out var outBlob))
                {
                    return null;
                }
                try
                {
                    var protectedBytes = new byte[outBlob.CbData];
                    Marshal.Copy((nint)outBlob.PbData, protectedBytes, 0, protectedBytes.Length);
                    return Convert.ToBase64String(protectedBytes);
                }
                finally
                {
                    if (outBlob.PbData is not null)
                    {
                        _ = LocalFree((nint)outBlob.PbData);
                    }
                }
            }
        }
        catch
        {
            return null;
        }
    }

    public static string? TryUnprotectFromBase64(string? protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64))
        {
            return null;
        }
        try
        {
            var protectedBytes = Convert.FromBase64String(protectedBase64.Trim());
            if (protectedBytes.Length == 0)
            {
                return null;
            }
            fixed (byte* inPtr = protectedBytes)
            fixed (byte* entPtr = Entropy)
            {
                var inBlob = new DataBlob { CbData = (uint)protectedBytes.Length, PbData = inPtr };
                var entBlob = new DataBlob { CbData = (uint)Entropy.Length, PbData = entPtr };
                if (!CryptUnprotectData(ref inBlob, 0, ref entBlob, 0, 0, CryptProtectUiForbidden, out var outBlob))
                {
                    return null;
                }
                try
                {
                    return Encoding.UTF8.GetString(outBlob.PbData, (int)outBlob.CbData);
                }
                finally
                {
                    if (outBlob.PbData is not null)
                    {
                        _ = LocalFree((nint)outBlob.PbData);
                    }
                }
            }
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>マルチモニター環境を考慮したウィンドウ位置・サイズ保存／復元ヘルパー。</summary>
internal static class WindowBoundsHelper
{
    public static bool TryApplyBounds(
        Form form,
        WindowBoundsSettings? bounds,
        int minWidth,
        int minHeight,
        int cascadeOffset = 0)
    {
        if (bounds is null || bounds.Width < minWidth || bounds.Height < minHeight)
        {
            return false;
        }

        var rect = new Rectangle(
            bounds.X + cascadeOffset,
            bounds.Y + cascadeOffset,
            Math.Max(minWidth, bounds.Width),
            Math.Max(minHeight, bounds.Height));

        if (!IsVisibleOnAnyScreen(rect))
        {
            // カスケードで画面外に出た場合のみ元座標で再判定する。
            rect = new Rectangle(bounds.X, bounds.Y, rect.Width, rect.Height);
            if (!IsVisibleOnAnyScreen(rect))
            {
                return false;
            }
        }

        form.StartPosition = FormStartPosition.Manual;
        form.Bounds = rect;
        if (bounds.Maximized)
        {
            form.WindowState = FormWindowState.Maximized;
        }
        return true;
    }

    public static WindowBoundsSettings CaptureBounds(Form form)
    {
        var rect = form.WindowState == FormWindowState.Normal ? form.Bounds : form.RestoreBounds;
        return new WindowBoundsSettings(
            rect.X,
            rect.Y,
            rect.Width,
            rect.Height,
            Maximized: form.WindowState == FormWindowState.Maximized);
    }

    public static WindowBoundsSettings FromRectangle(Rectangle rect, bool maximized = false) =>
        new(rect.X, rect.Y, rect.Width, rect.Height, maximized);

    private static bool IsVisibleOnAnyScreen(Rectangle rect)
    {
        foreach (var screen in Screen.AllScreens)
        {
            var inter = Rectangle.Intersect(screen.WorkingArea, rect);
            if (inter.Width >= 100 && inter.Height >= 60)
            {
                return true;
            }
        }
        return false;
    }
}
