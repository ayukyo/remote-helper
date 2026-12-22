using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace RemoteHelper;

/// <summary>Windows 凭据管理器里的 Generic Credential；mstsc 通过 TERMSRV/&lt;host&gt; 读取。</summary>
internal static class NativeCred
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(ref CREDENTIAL credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    public static void WriteGeneric(string target, string userName, string secret)
    {
        if (string.IsNullOrEmpty(target)) throw new ArgumentException("Credential target is required.");
        byte[] blob = string.IsNullOrEmpty(secret) ? Array.Empty<byte>() : Encoding.Unicode.GetBytes(secret);
        IntPtr blobPtr = IntPtr.Zero;
        try
        {
            if (blob.Length > 0)
            {
                blobPtr = Marshal.AllocCoTaskMem(blob.Length);
                Marshal.Copy(blob, 0, blobPtr, blob.Length);
            }
            var cred = new CREDENTIAL
            {
                Flags = 0,
                Type = CredTypeGeneric,
                TargetName = target,
                Comment = "Remote Helper RDP credential",
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                TargetAlias = null,
                UserName = userName ?? string.Empty,
            };
            if (!CredWriteW(ref cred, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            if (blobPtr != IntPtr.Zero)
            {
                if (blob.Length > 0)
                {
                    Marshal.Copy(new byte[blob.Length], 0, blobPtr, blob.Length);
                }
                Marshal.FreeCoTaskMem(blobPtr);
            }
            Array.Clear(blob, 0, blob.Length);
        }
    }

    internal static string ReadGeneric(string target, out string userName)
    {
        if (!CredReadW(target, CredTypeGeneric, 0, out IntPtr ptr))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(ptr);
            userName = cred.UserName ?? string.Empty;
            if (cred.CredentialBlobSize == 0 || cred.CredentialBlob == IntPtr.Zero) return string.Empty;
            byte[] blob = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, blob, 0, blob.Length);
            try { return Encoding.Unicode.GetString(blob); }
            finally { Array.Clear(blob, 0, blob.Length); }
        }
        finally
        {
            CredFree(ptr);
        }
    }

    public static void DeleteGeneric(string target)
    {
        if (!CredDeleteW(target, CredTypeGeneric, 0))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != ErrorNotFound) throw new Win32Exception(err);
        }
    }
}
