using System.Security.Cryptography;

namespace SqlServerMcp.Credentials;

// v1: magic/version | key ID | nonce | tag | ciphertext. The prefix through
// the key ID is authenticated as associated data. Only the ID is public.
internal sealed class VaultEnvelope(Guid keyId, byte[] key) : IDisposable
{
    private static ReadOnlySpan<byte> Signature => "SMCPVLT\x01"u8;
    private const int PrefixSize = 8 + 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = PrefixSize + NonceSize + TagSize;
    internal const int MaxPayloadSize = 16 * 1024 * 1024;
    internal const int MaxFileSize = HeaderSize + MaxPayloadSize;

    private readonly AesGcm _aes = new(key, TagSize);
    private byte[] _plaintext = [];
    internal VaultPayload Payload => new(_plaintext);

    internal static Guid ReadKeyId(ReadOnlySpan<byte> envelope)
    {
        if (envelope.Length < HeaderSize || !envelope.StartsWith(Signature))
        {
            throw new InvalidDataException();
        }

        return new Guid(envelope[Signature.Length..PrefixSize]);
    }

    internal void Decrypt(ReadOnlySpan<byte> envelope)
    {
        _plaintext = new byte[envelope.Length - HeaderSize];
        _aes.Decrypt(
            envelope.Slice(PrefixSize, NonceSize),
            envelope[HeaderSize..],
            envelope.Slice(PrefixSize + NonceSize, TagSize),
            _plaintext,
            envelope[..PrefixSize]);
    }

    internal byte[] Encrypt(ReadOnlySpan<byte> plaintext)
    {
        var envelope = new byte[HeaderSize + plaintext.Length];
        Signature.CopyTo(envelope);
        keyId.TryWriteBytes(envelope.AsSpan(Signature.Length));
        var nonce = envelope.AsSpan(PrefixSize, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        _aes.Encrypt(nonce, plaintext,
            envelope.AsSpan(HeaderSize),
            envelope.AsSpan(PrefixSize + NonceSize, TagSize),
            envelope.AsSpan(0, PrefixSize));
        return envelope;
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_plaintext);
        _aes.Dispose();
    }
}
