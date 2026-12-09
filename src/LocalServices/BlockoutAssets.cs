using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Arcanum.LocalServices;

public sealed record BlockoutPart(string Name, string Shape, Vector3 Position, Vector3 Size, string Color);
public sealed record BlockoutAsset(IReadOnlyList<BlockoutPart> Parts)
{
    public const string Example = """{"parts":[{"name":"Base","shape":"box","position":[0,0.25,0],"size":[2,0.5,2],"color":"#38658C"}]}""";

    public static JsonElement ResponseSchema()
    {
        using var schema = JsonDocument.Parse("""
            {"type":"object","required":["parts"],"properties":{"parts":{"type":"array","minItems":1,"maxItems":20,
             "items":{"type":"object","required":["name","shape","position","size","color"],"properties":{
               "name":{"type":"string"},"shape":{"enum":["box","cylinder","cone"]},
               "position":{"type":"array","minItems":3,"maxItems":3,"items":{"type":"number"}},
               "size":{"type":"array","minItems":3,"maxItems":3,"items":{"type":"number"}},
               "color":{"type":"string"}},"additionalProperties":false}}},"additionalProperties":false}
            """);
        return schema.RootElement.Clone();
    }

    public static BlockoutAsset Parse(string input)
    {
        try
        {
            using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 10 });
            var parts = json.RootElement.GetProperty("parts");
            if (parts.GetArrayLength() is < 1 or > 20)
                throw new InvalidDataException("Use one to twenty primitive parts.");
            return new(parts.EnumerateArray().Select(part =>
            {
                var shape = part.GetProperty("shape").GetString();
                var name = part.GetProperty("name").GetString()?.Trim() ?? "";
                var color = part.GetProperty("color").GetString() ?? "";
                var position = Vector(part.GetProperty("position"), -50, 50);
                var size = Vector(part.GetProperty("size"), 0.01f, 30);
                if (name.Length is < 1 or > 60 || shape is not ("box" or "cone" or "cylinder") ||
                    color.Length != 7 || color[0] != '#' || !color.AsSpan(1).ContainsOnlyHex())
                    throw new InvalidDataException("Each part needs a name, box/cylinder/cone shape, and a #RRGGBB color.");
                return new BlockoutPart(name, shape, position, size, color);
            }).ToArray());
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("The model returned an incomplete 3D blockout. Ask for a simpler prop.", error);
        }
    }

    public static IEnumerable<Vector3> Triangles(BlockoutPart part)
    {
        var size = part.Size * 0.5f;
        if (part.Shape == "box")
        {
            Vector3[] points =
            [
                new(-size.X,-size.Y,-size.Z), new(size.X,-size.Y,-size.Z),
                new(size.X,size.Y,-size.Z), new(-size.X,size.Y,-size.Z),
                new(-size.X,-size.Y,size.Z), new(size.X,-size.Y,size.Z),
                new(size.X,size.Y,size.Z), new(-size.X,size.Y,size.Z)
            ];
            int[] indices = [0,2,1, 0,3,2, 4,5,6, 4,6,7, 0,4,7, 0,7,3,
                1,2,6, 1,6,5, 3,7,6, 3,6,2, 0,1,5, 0,5,4];
            foreach (var index in indices)
                yield return points[index];
            yield break;
        }

        const int sides = 24;
        for (var side = 0; side < sides; side++)
        {
            var bottom = Ring(side, -size.Y);
            var next = Ring(side + 1, -size.Y);
            var top = part.Shape == "cone" ? new Vector3(0, size.Y, 0) : Ring(side, size.Y);
            yield return bottom;
            yield return top;
            yield return next;
            yield return Vector3.UnitY * -size.Y;
            yield return bottom;
            yield return next;
            if (part.Shape == "cylinder")
            {
                var topNext = Ring(side + 1, size.Y);
                yield return top;
                yield return topNext;
                yield return next;
                yield return Vector3.UnitY * size.Y;
                yield return topNext;
                yield return top;
            }
        }

        Vector3 Ring(int index, float y)
        {
            var angle = MathF.Tau * index / sides;
            return new(size.X * MathF.Cos(angle), y, size.Z * MathF.Sin(angle));
        }
    }

    public void ExportGlb(string path)
    {
        if (!Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Save this blockout with a .glb extension.");
        var buffers = new List<object>();
        var accessors = new List<object>();
        var meshes = new List<object>();
        var materials = new List<object>();
        var nodes = new List<object>();
        using var binary = new MemoryStream();
        using var positions = new BinaryWriter(binary, Encoding.UTF8, leaveOpen: true);
        foreach (var part in Parts)
        {
            var vertices = Triangles(part).ToArray();
            var component = Vector3.Abs(part.Size) * 0.5f;
            var positionId = WriteVectors(vertices, -component, component);
            var normals = new List<Vector3>(vertices.Length);
            for (var i = 0; i < vertices.Length; i += 3)
            {
                var normal = Vector3.Normalize(Vector3.Cross(vertices[i + 1] - vertices[i], vertices[i + 2] - vertices[i]));
                normals.AddRange([normal, normal, normal]);
            }
            var normalId = WriteVectors(normals);
            var mesh = meshes.Count;
            var material = materials.Count;
            nodes.Add(new { name = part.Name, mesh, translation = Components(part.Position) });
            materials.Add(new
            {
                name = part.Name,
                pbrMetallicRoughness = new
                {
                    baseColorFactor = new[] { Linear(part.Color, 1), Linear(part.Color, 3), Linear(part.Color, 5), 1f },
                    metallicFactor = 0, roughnessFactor = 0.8
                }
            });
            meshes.Add(new { primitives = new[] { new { attributes = new { POSITION = positionId, NORMAL = normalId }, material } } });
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            asset = new { version = "2.0", generator = "Arcanum" }, scene = 0,
            scenes = new[] { new { nodes = Enumerable.Range(0, nodes.Count).ToArray() } },
            nodes, meshes, materials, accessors, bufferViews = buffers, buffers = new[] { new { byteLength = binary.Length } }
        });
        var padding = (4 - json.Length % 4) % 4;
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".arcanum-{Guid.NewGuid():N}.glb");
        try
        {
            using (var output = new BinaryWriter(File.Create(temporary)))
            {
                output.Write(0x46546c67u);
                output.Write(2u);
                output.Write(checked((uint)(28 + json.Length + padding + binary.Length)));
                output.Write(json.Length + padding);
                output.Write(0x4e4f534au);
                output.Write(json);
                for (var i = 0; i < padding; i++)
                    output.Write((byte)0x20);
                output.Write(checked((int)binary.Length));
                output.Write(0x004e4942u);
                binary.Position = 0;
                binary.CopyTo(output.BaseStream);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }

        int WriteVectors(IReadOnlyList<Vector3> vectors, Vector3? min = null, Vector3? max = null)
        {
            var bufferView = buffers.Count;
            buffers.Add(new { buffer = 0, byteOffset = binary.Position, byteLength = vectors.Count * 12, target = 34962 });
            var accessor = accessors.Count;
            accessors.Add(min is { } low && max is { } high
                ? new { bufferView, componentType = 5126, count = vectors.Count, type = "VEC3",
                    min = Components(low), max = Components(high) }
                : (object)new { bufferView, componentType = 5126, count = vectors.Count, type = "VEC3" });
            foreach (var value in vectors)
            {
                positions.Write(value.X);
                positions.Write(value.Y);
                positions.Write(value.Z);
            }
            return accessor;
        }
    }

    private static float[] Components(Vector3 value) => [value.X, value.Y, value.Z];

    private static float Linear(string hex, int start)
    {
        var srgb = byte.Parse(hex.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f;
        return srgb <= 0.04045f ? srgb / 12.92f : MathF.Pow((srgb + 0.055f) / 1.055f, 2.4f);
    }

    private static Vector3 Vector(JsonElement vector, float min, float max)
    {
        if (vector.GetArrayLength() != 3)
            throw new InvalidDataException("Each 3D coordinate needs three values.");
        var values = vector.EnumerateArray().Select(item => item.GetSingle()).ToArray();
        if (values.Any(value => !float.IsFinite(value) || value < min || value > max))
            throw new InvalidDataException("A blockout part exceeds the permitted size or position.");
        return new(values[0], values[1], values[2]);
    }
}

internal static class HexColor
{
    internal static bool ContainsOnlyHex(this ReadOnlySpan<char> text)
    {
        foreach (var character in text)
            if (!char.IsAsciiHexDigit(character))
                return false;
        return true;
    }
}

