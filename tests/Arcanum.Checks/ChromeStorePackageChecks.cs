using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using Arcanum.Desktop;

internal static class ChromeStorePackageChecks
{
    internal static void Run()
    {
        CheckUpdates();
        using var developer = RSA.Create(2048);
        using var store = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var developerKey = developer.ExportSubjectPublicKeyInfo();
        var publisherKey = store.ExportSubjectPublicKeyInfo();
        var publisherHash = SHA256.HashData(publisherKey);
        var idBytes = SHA256.HashData(developerKey)[..16];
        var id = string.Concat(Convert.ToHexString(idBytes).Select(hex => (char)('a' + Convert.ToInt32(hex.ToString(), 16))));
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        using (var manifest = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
            manifest.Write("""{"manifest_version":3,"name":"Package check","version":"1.0"}""");

        var zipBytes = archive.ToArray();
        var signedHeader = Field(1, idBytes);
        var signedData = Join("CRX3 SignedData\0"u8.ToArray(), LittleEndian(signedHeader.Length), signedHeader, zipBytes);
        var developerProof = Proof(2, developerKey, developer.SignData(signedData, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var publisherProof = Proof(3, publisherKey, store.SignData(signedData, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        var header = Join(developerProof, publisherProof, Field(10_000, signedHeader));
        var package = Package(header, zipBytes);
        var verified = ChromeStorePackage.VerifyWithPublisher(new MemoryStream(package), id, publisherHash);
        Require(verified.Zip.SequenceEqual(zipBytes) && verified.PublicKey == Convert.ToBase64String(developerKey),
            "The verified archive and signing key must match the listing's package.");

        ExpectRejected(() => ChromeStorePackage.Verify(new MemoryStream(package), id),
            "Production trust must reject a package signed by a fixture publisher.");
        ExpectRejected(() => ChromeStorePackage.VerifyWithPublisher(new MemoryStream(package), new string('a', 32), publisherHash),
            "The signed package must match the requested listing.");
        ExpectRejected(() => ChromeStorePackage.VerifyWithPublisher(
            new MemoryStream(Package(Join(developerProof, Field(10_000, signedHeader)), zipBytes)), id, publisherHash),
            "A developer signature alone must not establish Web Store trust.");
        ExpectRejected(() => ChromeStorePackage.VerifyWithPublisher(
            new MemoryStream(Package(Join(publisherProof, Field(10_000, signedHeader)), zipBytes)), id, publisherHash),
            "A publisher signature alone must not establish extension identity.");
        var changedZip = zipBytes.ToArray();
        changedZip[^1] ^= 1;
        ExpectRejected(() => ChromeStorePackage.VerifyWithPublisher(new MemoryStream(Package(header, changedZip)), id, publisherHash),
            "The verification must cover the archive bytes.");
        ExpectRejected(() => ChromeStorePackage.VerifyWithPublisher(new MemoryStream(package[..18]), id, publisherHash),
            "A truncated package must report invalid package data.");
        Console.WriteLine("Chrome Store packages passed identity, publisher proof, developer proof, and archive integrity checks.");
    }

    private static void CheckUpdates()
    {
        const string id = "gebbhagfogifgggkldgodflihgfeippi";
        var current = ChromeWebStore.ParseExtensionVersion("4.1.7.0");
        string Response(string version, string server = "clients2.googleusercontent.com") => $"""
            <gupdate xmlns="http://www.google.com/update2/response">
              <app appid="{id}" status="ok"><updatecheck status="ok" version="{version}"
                codebase="https://{server}/crx/update.crx"/></app>
            </gupdate>
            """;
        Require(ChromeWebStore.ParseUpdate(Response("4.1.7"), id, current) is null &&
                ChromeWebStore.ParseUpdate(Response("4.1.6"), id, current) is null &&
                ChromeWebStore.ParseUpdate(Response("4.1.8"), id, current)?.Version > current,
            "Updates should only offer strictly newer versions and ignore trailing version zeroes.");
        ExpectRejected(() => ChromeWebStore.ParseUpdate(Response("4.1.8", "example.org"), id, current),
            "The update service must refer to a trusted package host.");
        Require(ChromeWebStore.ParseUpdate($"""
            <gupdate xmlns="http://www.google.com/update2/response">
              <app appid="{id}" status="ok"><updatecheck status="noupdate"/></app>
            </gupdate>
            """, id, current) is null, "The store can report no update without returning an archive.");
        ExpectRejected(() => ChromeWebStore.ParseExtensionVersion("1.65536"), "Chrome version components must fit in 16 bits.");
    }

    private static byte[] Package(byte[] header, byte[] zip) =>
        Join("Cr24"u8.ToArray(), LittleEndian(3), LittleEndian(header.Length), header, zip);

    private static byte[] Proof(int type, byte[] key, byte[] signature) =>
        Field(type, Join(Field(1, key), Field(2, signature)));

    private static byte[] Field(int number, byte[] data) => Join(Varint(number * 8 + 2), Varint(data.Length), data);

    private static byte[] Varint(int value)
    {
        var bytes = new List<byte>();
        while (value >= 128)
        {
            bytes.Add((byte)(value | 128));
            value >>= 7;
        }
        bytes.Add((byte)value);
        return bytes.ToArray();
    }

    private static byte[] LittleEndian(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(part => part).ToArray();

    private static void ExpectRejected(Action check, string message)
    {
        try { check(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException(message);
    }

    private static void Require(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }
}
