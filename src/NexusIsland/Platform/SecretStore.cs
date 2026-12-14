using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NexusIsland.Platform;

/// <summary>
/// Per-user secret storage backed by Windows DPAPI (CryptProtectData,
/// current-user scope). Values are stored as opaque blobs under
/// %APPDATA%\NexusIsland\secrets\&lt;name&gt;.dpapi — never in settings.json and
/// never logged. A blob can only be unprotected by the same Windows user on
/// this machine, which is exactly the trust boundary the AI key needs.
/// </summary>
internal sealed class SecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("NexusIsland.SecretStore.v1");
    private const uint CryptProtectUiForbidden = 0x1;

    private readonly string _dir;

    public SecretStore(string? dir = null)
    {
        _dir = dir ?? AppPaths.SecretsDir;
    }

    /// <summary>Protects and stores <paramref name="value"/> under <paramref name="name"/> (atomic write).</summary>
    public void Save(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        string path = PathFor(name);
        byte[] plain = Encoding.UTF8.GetBytes(value);
        byte[] blob;
        try
        {
            blob = Protect(plain);
        }
        finally
        {
            Array.Clear(plain);
        }

        Directory.CreateDirectory(_dir);
        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, blob);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Returns the stored secret, or null when missing/corrupt/not unprotectable.</summary>
    public string? TryLoad(string name)
    {
        string path = PathFor(name);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            byte[] plain = Unprotect(File.ReadAllBytes(path));
            try
            {
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                Array.Clear(plain);
            }
        }
        catch (Exception ex)
        {
            // Never log the value; the filename and error kind are enough to debug.
            FileLogger.Write($"secret '{name}' load failed: {ex.GetType().Name}");
            return null;
        }
    }

    public bool Exists(string name) => File.Exists(PathFor(name));

    public void Delete(string name)
    {
        string path = PathFor(name);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private string PathFor(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64
            || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')))
        {
            throw new ArgumentException("Secret name must be 1-64 chars of letters, digits, '-', '.', '_'.", nameof(name));
        }

        return Path.Combine(_dir, name + ".dpapi");
    }

    private static byte[] Protect(byte[] data)
    {
        var input = new DataBlob(data);
        var entropy = new DataBlob(Entropy);
        try
        {
            if (!Native.CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out DataBlob output))
            {
                throw new InvalidOperationException($"DPAPI protect failed (Win32 {Marshal.GetLastWin32Error()}).");
            }

            return output.ToArrayAndFree();
        }
        finally
        {
            input.Free();
            entropy.Free();
        }
    }

    private static byte[] Unprotect(byte[] data)
    {
        var input = new DataBlob(data);
        var entropy = new DataBlob(Entropy);
        try
        {
            if (!Native.CryptUnprotectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out DataBlob output))
            {
                throw new InvalidOperationException($"DPAPI unprotect failed (Win32 {Marshal.GetLastWin32Error()}).");
            }

            return output.ToArrayAndFree();
        }
        finally
        {
            input.Free();
            entropy.Free();
        }
    }

    /// <summary>CRYPT_DATA_BLOB wrapper that owns its unmanaged buffer.</summary>
    private struct DataBlob
    {
        public uint CbData;
        public IntPtr Data;

        public DataBlob(byte[] bytes)
        {
            CbData = (uint)bytes.Length;
            Data = Marshal.AllocHGlobal(Math.Max(1, bytes.Length));
            Marshal.Copy(bytes, 0, Data, bytes.Length);
        }

        /// <summary>Copies the bytes out and frees the DPAPI-allocated buffer (LocalFree).</summary>
        public byte[] ToArrayAndFree()
        {
            try
            {
                var result = new byte[CbData];
                if (CbData > 0 && Data != IntPtr.Zero)
                {
                    Marshal.Copy(Data, result, 0, (int)CbData);
                }

                return result;
            }
            finally
            {
                if (Data != IntPtr.Zero)
                {
                    Native.LocalFree(Data);
                    Data = IntPtr.Zero;
                }
            }
        }

        public void Free()
        {
            if (Data != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(Data);
                Data = IntPtr.Zero;
            }
        }
    }

    private static class Native
    {
        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CryptProtectData(
            ref DataBlob dataIn, string? description, ref DataBlob entropy, IntPtr reserved,
            IntPtr promptStruct, uint flags, out DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CryptUnprotectData(
            ref DataBlob dataIn, string? description, ref DataBlob entropy, IntPtr reserved,
            IntPtr promptStruct, uint flags, out DataBlob dataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr LocalFree(IntPtr memory);
    }
}
