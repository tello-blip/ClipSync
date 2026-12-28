using System.Security.Cryptography;

namespace ClipSync;

/// <summary>Protects the key with DPAPI: only this Windows user can read it.</summary>
sealed class DpapiProtector : IKeyProtector
{
    public byte[] Protect(byte[] key) => ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] stored) => ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser);
}
