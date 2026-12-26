using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SqlServerMcp.Credentials;

// Generic Credential Manager blobs are binary. They belong to the logged-on
// user and persist across logons on this machine only (no enterprise roaming).
internal sealed class WindowsVaultKeyStore : IVaultKeyStore
{
    private const uint Generic = 1;
    private const uint LocalMachine = 2;
    private const int NotFound = 1168;

    private static string Target(Guid keyId) => $"SqlServerMcp/Vault/{keyId:N}";

    public void Read(Guid keyId, byte[] destination)
    {
        if (!CredReadW(Target(keyId), Generic, 0, out var pointer))
        {
            throw new CryptographicException();
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.Blob == 0 || credential.BlobSize != destination.Length)
            {
                throw new CryptographicException();
            }

            Marshal.Copy(credential.Blob, destination, 0, destination.Length);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public void Create(Guid keyId, byte[] key)
    {
        var target = Target(keyId);
        // CredWrite is an upsert. Only write a freshly generated random ID
        // after the system positively reports that the target does not exist.
        if (CredReadW(target, Generic, 0, out var existing))
        {
            CredFree(existing);
            throw new CryptographicException();
        }

        if (Marshal.GetLastPInvokeError() != NotFound)
        {
            throw new CryptographicException();
        }

        var pinned = GCHandle.Alloc(key, GCHandleType.Pinned);
        try
        {
            var credential = new Credential
            {
                Type = Generic,
                TargetName = target,
                BlobSize = (uint)key.Length,
                Blob = pinned.AddrOfPinnedObject(),
                Persist = LocalMachine,
                UserName = "SqlServerMcp"
            };

            if (!CredWriteW(in credential, 0))
            {
                throw new CryptographicException();
            }
        }
        finally
        {
            pinned.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public nint Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public nint Blob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public nint TargetAlias;
        public string UserName;
    }

    [DllImport("Advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out nint credential);

    [DllImport("Advapi32.dll", ExactSpelling = true)]
    private static extern bool CredWriteW(in Credential credential, uint flags);

    [DllImport("Advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(nint credential);
}
