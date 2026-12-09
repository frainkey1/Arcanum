using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace Arcanum.Desktop;

internal static class ChromeStorePackage
{
    private const int MaxHeaderBytes = 1024 * 1024;
    private const int MaxArchiveBytes = 64 * 1024 * 1024;
    internal const int MaximumDownloadBytes = 12 + MaxHeaderBytes + MaxArchiveBytes;
    private const int MaxProofs = 32;
    private const int RsaProof = 2;
    private const int EcdsaProof = 3;
    private const int SignedData = 10_000;

    // Chromium's production Chrome Web Store publisher key, components/crx_file/crx_verifier.cc.
    private static readonly byte[] PublisherHash = Convert.FromHexString(
        "61F7F2A6BFCF74CD0BC1FE2497CC9B04254C658F79F2145392867EA8366367CF");

    internal static (byte[] Zip, string PublicKey) Verify(Stream package, string expectedId) =>
        VerifyWithPublisher(package, expectedId, PublisherHash);

    internal static (byte[] Zip, string PublicKey) VerifyWithPublisher(Stream package, string expectedId,
        ReadOnlySpan<byte> requiredPublisherHash)
    {
        try
        {
            return ReadPackage(package, expectedId, requiredPublisherHash);
        }
        catch (EndOfStreamException error)
        {
            throw new InvalidDataException("The extension package ended before its header was complete.", error);
        }
        catch (CryptographicException error)
        {
            throw new InvalidDataException("The extension package contains an invalid signing key or signature.", error);
        }
    }

    private static (byte[] Zip, string PublicKey) ReadPackage(Stream package, string expectedId,
        ReadOnlySpan<byte> requiredPublisherHash)
    {
        Span<byte> preamble = stackalloc byte[12];
        package.ReadExactly(preamble);
        if (!preamble[..4].SequenceEqual("Cr24"u8) || BinaryPrimitives.ReadUInt32LittleEndian(preamble[4..]) != 3)
            throw new InvalidDataException("Chrome Web Store packages must use the CRX3 format.");

        var headerLength = BinaryPrimitives.ReadUInt32LittleEndian(preamble[8..]);
        if (headerLength is 0 or > MaxHeaderBytes)
            throw new InvalidDataException("The extension package header has an invalid size.");

        var header = new byte[headerLength];
        package.ReadExactly(header);
        if (header.AsSpan().IndexOf("PK\x05\x06"u8) >= 0 || header.AsSpan().IndexOf("PK\x06\x07"u8) >= 0 ||
            header.AsSpan().IndexOf("PK\x06\x06"u8) >= 0)
            throw new InvalidDataException("The extension package header contains a ZIP end marker.");

        var signedHeader = RequiredBytes(header, SignedData);
        var id = RequiredBytes(signedHeader, 1);
        if (id.Length != 16 || ExtensionId(id) != expectedId)
            throw new InvalidDataException("The extension package does not match the Chrome Web Store listing.");

        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData("CRX3 SignedData\0"u8);
        Span<byte> signedHeaderSize = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(signedHeaderSize, signedHeader.Length);
        digest.AppendData(signedHeaderSize);
        digest.AppendData(signedHeader);

        using var archive = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = package.Read(buffer)) > 0)
        {
            if (archive.Length > MaxArchiveBytes - read)
                throw new InvalidDataException("The extension archive is too large.");
            digest.AppendData(buffer.AsSpan(0, read));
            archive.Write(buffer.AsSpan(0, read));
        }
        if (!archive.GetBuffer().AsSpan(0, (int)archive.Length).StartsWith("PK\x03\x04"u8))
            throw new InvalidDataException("The extension package does not contain a ZIP archive.");

        var developerKey = VerifyProofs(header, id, digest.GetHashAndReset(), requiredPublisherHash);
        return (archive.ToArray(), developerKey);
    }

    private static string VerifyProofs(ReadOnlySpan<byte> header, ReadOnlySpan<byte> id, ReadOnlySpan<byte> digest,
        ReadOnlySpan<byte> requiredPublisherHash)
    {
        var fields = new ProtobufFields(header);
        string? developerKey = null;
        var publisherVerified = false;
        var proofCount = 0;
        while (fields.Read(out var field, out var value))
        {
            if (field is not (RsaProof or EcdsaProof))
                continue;
            if (++proofCount > MaxProofs)
                throw new InvalidDataException("The extension package declares too many signatures.");

            var publicKey = RequiredBytes(value, 1);
            var signature = RequiredBytes(value, 2);
            if (publicKey.Length > 2048 || signature.Length > 1024 || !VerifySignature(field, publicKey, signature, digest))
                throw new InvalidDataException("The extension package signature is invalid.");

            var keyHash = SHA256.HashData(publicKey);
            if (keyHash.AsSpan(0, 16).SequenceEqual(id))
                developerKey = Convert.ToBase64String(publicKey);
            if (keyHash.AsSpan().SequenceEqual(requiredPublisherHash))
                publisherVerified = true;
        }

        if (!publisherVerified || developerKey is null)
            throw new InvalidDataException("The extension package is missing a valid store or developer signature.");
        return developerKey;
    }

    private static bool VerifySignature(int algorithm, ReadOnlySpan<byte> key, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> digest)
    {
        if (algorithm == RsaProof)
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(key, out var consumed);
            return consumed == key.Length && rsa.KeySize <= 8192 &&
                rsa.VerifyHash(digest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(key, out var ecConsumed);
        return ecConsumed == key.Length && ecdsa.KeySize == 256 &&
            ecdsa.VerifyHash(digest, signature, DSASignatureFormat.Rfc3279DerSequence);
    }

    private static string ExtensionId(ReadOnlySpan<byte> value)
    {
        Span<char> id = stackalloc char[32];
        for (var index = 0; index < value.Length; index++)
        {
            id[index * 2] = (char)('a' + (value[index] >> 4));
            id[index * 2 + 1] = (char)('a' + (value[index] & 15));
        }
        return new string(id);
    }

    private static ReadOnlySpan<byte> RequiredBytes(ReadOnlySpan<byte> data, int number)
    {
        var fields = new ProtobufFields(data);
        ReadOnlySpan<byte> result = default;
        var found = false;
        while (fields.Read(out var field, out var value))
        {
            if (field != number)
                continue;
            if (found || value.IsEmpty)
                throw new InvalidDataException("The extension package header contains an invalid field.");
            result = value;
            found = true;
        }
        if (!found)
            throw new InvalidDataException("The extension package header is missing a required field.");
        return result;
    }

    private ref struct ProtobufFields
    {
        private readonly ReadOnlySpan<byte> data;
        private int offset;

        internal ProtobufFields(ReadOnlySpan<byte> data) => this.data = data;

        // CRX3 uses a small protobuf schema. Skip unknown scalar fields and reject malformed framing.
        internal bool Read(out int field, out ReadOnlySpan<byte> value)
        {
            field = 0;
            value = default;
            if (offset == data.Length)
                return false;

            var tag = ReadVarint();
            const uint maxFieldNumber = (1 << 29) - 1;
            if ((tag >> 3) is 0 or > maxFieldNumber)
                throw new InvalidDataException("The extension package header contains an invalid field tag.");
            field = (int)(tag >> 3);
            switch (tag & 7)
            {
                case 0:
                    ReadVarint();
                    break;
                case 1:
                    ReadBytes(8);
                    break;
                case 2:
                    value = ReadBytes(ReadVarint());
                    break;
                case 5:
                    ReadBytes(4);
                    break;
                default:
                    throw new InvalidDataException("The extension package header contains an invalid field type.");
            }
            return true;
        }

        private ulong ReadVarint()
        {
            ulong result = 0;
            for (var shift = 0; shift < 64 && offset < data.Length; shift += 7)
            {
                var next = data[offset++];
                if (shift == 63 && next > 1)
                    break;
                result |= (ulong)(next & 0x7F) << shift;
                if ((next & 0x80) == 0)
                    return result;
            }
            throw new InvalidDataException("The extension package header contains an invalid integer.");
        }

        private ReadOnlySpan<byte> ReadBytes(ulong length)
        {
            if (length > (ulong)(data.Length - offset))
                throw new InvalidDataException("The extension package header contains a truncated field.");
            var result = data.Slice(offset, (int)length);
            offset += (int)length;
            return result;
        }
    }
}
