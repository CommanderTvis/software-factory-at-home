// Криптография, сжатие, контрольные суммы, XML.
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml.Linq;

var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 3000).Select(i => $"item {i % 97};")));
Console.WriteLine($"{Convert.ToHexString(MD5.HashData(data))} {Convert.ToHexString(SHA1.HashData(data))}");
Console.WriteLine($"{Convert.ToHexString(SHA256.HashData(data))} {Convert.ToHexString(SHA512.HashData(data))[..32]} {Convert.ToHexString(HMACSHA256.HashData("key"u8, data))}");
Console.WriteLine(Convert.ToHexString(Rfc2898DeriveBytes.Pbkdf2("password", "saltsalt"u8, 1000, HashAlgorithmName.SHA256, 24)));
using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
{
    foreach (var part in data.Chunk(777))
        hash.AppendData(part);
    Console.WriteLine(Convert.ToHexString(hash.GetHashAndReset())[..16]);
}
using (var aes = Aes.Create())
{
    aes.Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
    var iv = new byte[16];
    var encrypted = aes.EncryptCbc(data, iv);
    Console.WriteLine($"{encrypted.Length} {Convert.ToHexString(encrypted[^8..])} {aes.DecryptCbc(encrypted, iv).SequenceEqual(data)}");
    encrypted[^1] ^= 1;
    try
    {
        aes.DecryptCbc(encrypted, iv);
        Console.WriteLine("read");
    }
    catch (CryptographicException e)
    {
        Console.WriteLine(e.Message);
    }
}
using (var gcm = new AesGcm(new byte[16], 16))
{
    byte[] cipher = new byte[data.Length], tag = new byte[16], plain = new byte[data.Length];
    gcm.Encrypt(new byte[12], data, cipher, tag);
    gcm.Decrypt(new byte[12], cipher, tag, plain);
    Console.WriteLine($"{Convert.ToHexString(tag)} {plain.SequenceEqual(data)}");
    tag[0]++;
    try
    {
        gcm.Decrypt(new byte[12], cipher, tag, plain);
    }
    catch (AuthenticationTagMismatchException e)
    {
        Console.WriteLine(e.Message);
    }
}
using (var rsa = RSA.Create(2048))
using (var other = RSA.Create())
{
    var signature = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    other.ImportSubjectPublicKeyInfo(rsa.ExportSubjectPublicKeyInfo(), out _);
    Console.WriteLine($"{signature.Length} {other.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)} {other.VerifyData(data[1..], signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)}");
}
using (var curve = ECDsa.Create(ECCurve.NamedCurves.nistP256))
    Console.WriteLine(curve.VerifyData(data, curve.SignData(data, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256));
Console.WriteLine($"{RandomNumberGenerator.GetBytes(16).Length} {RandomNumberGenerator.GetInt32(5) < 5} {CryptographicOperations.FixedTimeEquals([1, 2], [1, 2])}");

foreach (var (name, pack, unpack) in new (string, Func<Stream, Stream>, Func<Stream, Stream>)[]
{
    ("gzip", s => new GZipStream(s, CompressionLevel.Optimal), s => new GZipStream(s, CompressionMode.Decompress)),
    ("deflate", s => new DeflateStream(s, CompressionLevel.Fastest), s => new DeflateStream(s, CompressionMode.Decompress)),
    ("zlib", s => new ZLibStream(s, CompressionLevel.SmallestSize), s => new ZLibStream(s, CompressionMode.Decompress)),
    ("brotli", s => new BrotliStream(s, CompressionLevel.Optimal), s => new BrotliStream(s, CompressionMode.Decompress)),
})
{
    var packed = new MemoryStream();
    using (var stream = pack(packed))
        stream.Write(data);
    var bytes = packed.ToArray();
    using var back = new MemoryStream();
    using (var stream = unpack(new MemoryStream(bytes)))
        stream.CopyTo(back);
    Console.WriteLine($"{name} {bytes.Length} {back.ToArray().SequenceEqual(data)}");
    try
    {
        using var broken = unpack(new MemoryStream([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]));
        broken.CopyTo(Stream.Null);
        Console.WriteLine("read");
    }
    catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
    {
        Console.WriteLine($"{e.GetType().Name} {e.Message}");
    }
}
var archive = new MemoryStream();
using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
    for (var i = 0; i < 3; i++)
    {
        var entry = zip.CreateEntry($"dir/{i}.txt");
        entry.LastWriteTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var stream = entry.Open();
        stream.Write(data, 0, 1000 * (i + 1));
    }
using (var zip = new ZipArchive(archive, ZipArchiveMode.Read))
    Console.WriteLine(string.Join(' ', zip.Entries.Select(e => $"{e.FullName}:{e.Length}:{e.CompressedLength}:{e.Crc32:x}")));
var tar = new MemoryStream();
using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
    writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "file") { DataStream = new MemoryStream(data) });
tar.Position = 0;
using (var reader = new TarReader(tar))
    Console.WriteLine($"{reader.GetNextEntry()!.Length} {reader.GetNextEntry() is null}");
var xml = XDocument.Parse("""<root xmlns:x="urn:x"><a id="1">t&amp;x</a><x:b/><!-- c --><a id="2"><![CDATA[<raw>]]></a></root>""");
xml.Root!.Add(new XElement("new", new XAttribute("q", "\"'<"), "text"));
Console.WriteLine($"{xml.Descendants("a").Sum(a => (int)a.Attribute("id")!)} {xml.Root.Element("{urn:x}b")!.Name} {xml}");
try
{
    XDocument.Parse("<a><b></a>");
}
catch (System.Xml.XmlException e)
{
    Console.WriteLine(e.Message);
}
