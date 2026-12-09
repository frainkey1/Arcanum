using System.Globalization;
using System.Numerics;

namespace Arcanum.LocalServices;

internal static class StaticMeshFormats
{
    private const int MaxTriangles = 500_000;
    private const long MaxBytes = 48 * 1024 * 1024;
    private readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C);

    public static void Convert(string source, string output, CancellationToken token)
    {
        var info = new FileInfo(source);
        if (info.Length > MaxBytes)
            throw new InvalidDataException("Choose a static mesh up to 48 MiB.");
        var obj = Path.GetExtension(source).Equals(".obj", StringComparison.OrdinalIgnoreCase);
        var triangles = obj ? ReadObj(source, token) : ReadStl(source, token);
        if (triangles.Count == 0)
            throw new InvalidDataException("The mesh has no triangles.");
        if (obj)
            WriteStl(output, triangles, token);
        else
            WriteObj(output, triangles, token);
    }

    private static List<Triangle> ReadObj(string path, CancellationToken token)
    {
        var vertices = new List<Vector3>();
        var triangles = new List<Triangle>();
        foreach (var line in File.ReadLines(path))
        {
            token.ThrowIfCancellationRequested();
            var values = Fields(line);
            if (values.Length == 0)
                continue;
            if (values[0] == "v" && values.Length >= 4)
            {
                vertices.Add(ParseVector(values));
                if (vertices.Count > 1_000_000)
                    throw new InvalidDataException("The OBJ has too many vertices.");
            }
            else if (values[0] == "f")
            {
                if (values.Length != 4)
                    throw new InvalidDataException("This OBJ contains polygon faces. Triangulate the mesh before converting to STL.");
                Add(triangles, new(Vertex(values[1]), Vertex(values[2]), Vertex(values[3])));
            }
        }
        return triangles;

        Vector3 Vertex(string field)
        {
            var slash = field.IndexOf('/');
            var index = int.Parse(slash < 0 ? field.AsSpan() : field.AsSpan(0, slash),
                NumberStyles.Integer, CultureInfo.InvariantCulture);
            index = index < 0 ? vertices.Count + index : index - 1;
            return index >= 0 && index < vertices.Count ? vertices[index]
                : throw new InvalidDataException("An OBJ face references a missing vertex.");
        }
    }

    private static List<Triangle> ReadStl(string path, CancellationToken token)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        if (stream.Length >= 84)
        {
            stream.Position = 80;
            var count = reader.ReadUInt32();
            if (stream.Length == 84L + 50L * count)
            {
                if (count > MaxTriangles)
                    throw new InvalidDataException("The STL has too many triangles.");
                var binary = new List<Triangle>((int)count);
                for (var face = 0; face < count; face++)
                {
                    token.ThrowIfCancellationRequested();
                    stream.Position += 12;
                    binary.Add(new(ReadVector(), ReadVector(), ReadVector()));
                    stream.Position += 2;
                }
                return binary;
            }
        }
        stream.Position = 0;
        using var text = new StreamReader(stream);
        var triangles = new List<Triangle>();
        var vertices = new List<Vector3>(3);
        while (text.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            var values = Fields(line);
            if (values.Length == 0)
                continue;
            if (values[0] == "vertex" && values.Length == 4 && vertices.Count < 3)
                vertices.Add(ParseVector(values));
            else if (values[0] == "endfacet" && vertices.Count == 3)
            {
                Add(triangles, new(vertices[0], vertices[1], vertices[2]));
                vertices.Clear();
            }
            else if (values[0] is "vertex" or "endfacet")
                throw new InvalidDataException("A text STL face must have three vertices.");
        }
        if (vertices.Count != 0)
            throw new InvalidDataException("The text STL ended during a face.");
        return triangles;

        Vector3 ReadVector() => CheckedVector(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
    }

    private static void WriteStl(string path, IReadOnlyList<Triangle> triangles, CancellationToken token)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write(new byte[80]);
        writer.Write((uint)triangles.Count);
        foreach (var triangle in triangles)
        {
            token.ThrowIfCancellationRequested();
            var cross = Vector3.Cross(triangle.B - triangle.A, triangle.C - triangle.A);
            var length = cross.Length();
            WriteVector(float.IsFinite(length) && length > 0 ? cross / length : Vector3.Zero);
            WriteVector(triangle.A);
            WriteVector(triangle.B);
            WriteVector(triangle.C);
            writer.Write((ushort)0);
        }

        void WriteVector(Vector3 value)
        {
            writer.Write(value.X);
            writer.Write(value.Y);
            writer.Write(value.Z);
        }
    }

    private static void WriteObj(string path, IReadOnlyList<Triangle> triangles, CancellationToken token)
    {
        using var writer = new StreamWriter(path);
        var index = 1;
        foreach (var triangle in triangles)
        {
            token.ThrowIfCancellationRequested();
            Vertex(triangle.A);
            Vertex(triangle.B);
            Vertex(triangle.C);
            writer.WriteLine(FormattableString.Invariant($"f {index} {index + 1} {index + 2}"));
            index += 3;
        }

        void Vertex(Vector3 value) =>
            writer.WriteLine(FormattableString.Invariant($"v {value.X:R} {value.Y:R} {value.Z:R}"));
    }

    private static string[] Fields(string line)
    {
        var comment = line.IndexOf('#');
        return (comment < 0 ? line : line[..comment]).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }

    private static Vector3 ParseVector(string[] fields) => CheckedVector(
        float.Parse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture),
        float.Parse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture),
        float.Parse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture));

    private static Vector3 CheckedVector(float x, float y, float z) =>
        float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z) ? new(x, y, z)
            : throw new InvalidDataException("Mesh coordinates must be finite.");

    private static void Add(List<Triangle> triangles, Triangle value)
    {
        if (triangles.Count >= MaxTriangles)
            throw new InvalidDataException("The mesh exceeds 500,000 triangles.");
        triangles.Add(value);
    }
}

