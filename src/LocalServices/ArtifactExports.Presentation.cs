using System.IO.Compression;
using System.Xml.Linq;

namespace Arcanum.LocalServices;

public static partial class ArtifactExports
{
    private const long SlideWidth = 12_192_000;
    private const long SlideHeight = 6_858_000;

    private static void WritePresentation(ZipArchive package, OfficeDraft draft)
    {
        var p = Presentation;
        var a = Drawing;
        var parts = new List<(string Part, string Type)>
        {
            ("ppt/presentation.xml", "presentationml.presentation.main"),
            ("ppt/slideMasters/slideMaster1.xml", "presentationml.slideMaster"),
            ("ppt/slideLayouts/slideLayout1.xml", "presentationml.slideLayout"),
            ("ppt/notesMasters/notesMaster1.xml", "presentationml.notesMaster"),
            ("ppt/theme/theme1.xml", "theme")
        };
        var links = new List<(int Id, string Kind, string Target)>
        {
            (1, "slideMaster", "slideMasters/slideMaster1.xml"),
            (2, "notesMaster", "notesMasters/notesMaster1.xml")
        };
        // Give each deck a cover and keep the user's generated slides editable.
        var slides = new[] { new OfficeSlide(draft.Title, [], "") }.Concat(draft.Slides).ToArray();
        for (var index = 0; index < slides.Length; index++)
        {
            var n = index + 1;
            var slide = slides[index];
            parts.Add(($"ppt/slides/slide{n}.xml", "presentationml.slide"));
            parts.Add(($"ppt/notesSlides/notesSlide{n}.xml", "presentationml.notesSlide"));
            links.Add((n + 2, "slide", $"slides/slide{n}.xml"));
            WriteXmlPart(package, $"ppt/slides/_rels/slide{n}.xml.rels", OfficeRelationships(
                (1, "slideLayout", "../slideLayouts/slideLayout1.xml"),
                (2, "notesSlide", $"../notesSlides/notesSlide{n}.xml")));
            WriteXmlPart(package, $"ppt/notesSlides/_rels/notesSlide{n}.xml.rels", OfficeRelationships(
                (1, "notesMaster", "../notesMasters/notesMaster1.xml"),
                (2, "slide", $"../slides/slide{n}.xml")));
            WriteXmlPart(package, $"ppt/slides/slide{n}.xml", BuildSlide(slide, n));
            WriteXmlPart(package, $"ppt/notesSlides/notesSlide{n}.xml", new XElement(p + "notes",
                PresentationContent(null, NotesBody(slide.Notes)), ColorMapOverride()));
        }
        WriteXmlPart(package, "[Content_Types].xml", OfficeTypes(parts));
        WriteXmlPart(package, "_rels/.rels", OfficeRelationships((1, "officeDocument", "ppt/presentation.xml")));
        WriteXmlPart(package, "ppt/_rels/presentation.xml.rels", OfficeRelationships(links.ToArray()));
        WriteXmlPart(package, "ppt/presentation.xml", new XElement(p + "presentation",
            new XElement(p + "sldMasterIdLst", new XElement(p + "sldMasterId", new XAttribute("id", 2147483648L), Link(1))),
            new XElement(p + "notesMasterIdLst", new XElement(p + "notesMasterId", Link(2))),
            new XElement(p + "sldIdLst", slides.Select((_, i) =>
                new XElement(p + "sldId", new XAttribute("id", 256 + i), Link(3 + i)))),
            new XElement(p + "sldSz", new XAttribute("cx", SlideWidth), new XAttribute("cy", SlideHeight)),
            new XElement(p + "notesSz", new XAttribute("cx", 6_858_000), new XAttribute("cy", 9_144_000))));
        WriteXmlPart(package, "ppt/slideMasters/_rels/slideMaster1.xml.rels", OfficeRelationships(
            (1, "slideLayout", "../slideLayouts/slideLayout1.xml"), (2, "theme", "../theme/theme1.xml")));
        WriteXmlPart(package, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", OfficeRelationships(
            (1, "slideMaster", "../slideMasters/slideMaster1.xml")));
        WriteXmlPart(package, "ppt/notesMasters/_rels/notesMaster1.xml.rels", OfficeRelationships(
            (1, "theme", "../theme/theme1.xml")));
        WriteXmlPart(package, "ppt/slideMasters/slideMaster1.xml", new XElement(p + "sldMaster",
            PresentationContent("F4F7FA"), MasterColorMap(),
            new XElement(p + "sldLayoutIdLst", new XElement(p + "sldLayoutId", new XAttribute("id", 2147483649L), Link(1))),
            new XElement(p + "txStyles", new XElement(p + "titleStyle"), new XElement(p + "bodyStyle"), new XElement(p + "otherStyle"))));
        WriteXmlPart(package, "ppt/slideLayouts/slideLayout1.xml", new XElement(p + "sldLayout",
            new XAttribute("type", "blank"), new XAttribute("preserve", 1), PresentationContent(null), ColorMapOverride()));
        WriteXmlPart(package, "ppt/notesMasters/notesMaster1.xml", new XElement(p + "notesMaster",
            PresentationContent(null, NotesBody("")), MasterColorMap(), new XElement(p + "notesStyle")));
        WriteXmlPart(package, "ppt/theme/theme1.xml", BuildTheme());

        XElement ColorMapOverride() => new(p + "clrMapOvr", new XElement(a + "masterClrMapping"));
        XElement MasterColorMap() => new(p + "clrMap", new XAttribute("bg1", "lt1"), new XAttribute("tx1", "dk1"),
            new XAttribute("bg2", "lt2"), new XAttribute("tx2", "dk2"),
            Enumerable.Range(1, 6).Select(i => new XAttribute($"accent{i}", $"accent{i}")),
            new XAttribute("hlink", "hlink"), new XAttribute("folHlink", "folHlink"));
    }

    private static XElement BuildSlide(OfficeSlide slide, int number)
    {
        var cover = number == 1;
        var shapes = new List<XElement>
        {
            Shape(2, "Accent", 730_000, cover ? 2_165_000 : 584_000, 820_000, 72_000, "2DA6A0"),
            Shape(3, "Title", 700_000, cover ? 2_495_000 : 890_000, 10_780_000, cover ? 2_300_000 : 1_360_000,
                null, [slide.Title], cover ? 4900 : 3400, cover ? "FFFFFF" : "142949", true)
        };
        if (!cover)
        {
            shapes.Add(Shape(4, "Bullet points", 800_000, 2_430_000, 10_380_000, 3_560_000,
                null, slide.Bullets, slide.Bullets.Count >= 4 ? 2150 : 2450, "263A53", false, bullets: true));
            shapes.Add(Shape(5, "Slide number", 10_630_000, 6_230_000, 990_000, 380_000,
                null, [(number - 1).ToString(System.Globalization.CultureInfo.InvariantCulture)], 1400, "466783", true));
        }
        return new XElement(Presentation + "sld", PresentationContent(cover ? "142949" : "F4F7FA", shapes.ToArray()),
            new XElement(Presentation + "clrMapOvr", new XElement(Drawing + "masterClrMapping")));
    }

    private static XElement PresentationContent(string? background, params XElement[] shapes)
    {
        var p = Presentation;
        var a = Drawing;
        return new XElement(p + "cSld", background is null ? null :
            new XElement(p + "bg", new XElement(p + "bgPr", Solid(background), new XElement(a + "effectLst"))),
            new XElement(p + "spTree",
                new XElement(p + "nvGrpSpPr", NonvisualName(1, ""), new XElement(p + "cNvGrpSpPr"), new XElement(p + "nvPr")),
                new XElement(p + "grpSpPr", new XElement(a + "xfrm", Coordinate("off", "x", 0, "y", 0),
                    Coordinate("ext", "cx", 0, "cy", 0), Coordinate("chOff", "x", 0, "y", 0), Coordinate("chExt", "cx", 0, "cy", 0))),
                shapes));
    }

    private static XElement NotesBody(string notes) => Shape(2, "Speaker notes", 520_000, 4_613_000, 5_785_000, 3_943_000,
        null, notes.ReplaceLineEndings("\n").Split('\n'), 1200, "16263C", false, note: true);

    private static XElement Shape(int id, string name, long x, long y, long width, long height, string? fill,
        IReadOnlyList<string>? lines = null, int size = 1800, string color = "142949", bool bold = false, bool bullets = false, bool note = false)
    {
        var p = Presentation;
        var a = Drawing;
        return new XElement(p + "sp",
            new XElement(p + "nvSpPr", NonvisualName(id, name),
                new XElement(p + "cNvSpPr", lines is null || note ? null : new XAttribute("txBox", 1)),
                new XElement(p + "nvPr", note ? new XElement(p + "ph", new XAttribute("type", "body"), new XAttribute("idx", 1)) : null)),
            new XElement(p + "spPr",
                new XElement(a + "xfrm", Coordinate("off", "x", x, "y", y), Coordinate("ext", "cx", width, "cy", height)),
                new XElement(a + "prstGeom", new XAttribute("prst", "rect"), new XElement(a + "avLst")),
                fill is null ? new XElement(a + "noFill") : Solid(fill), new XElement(a + "ln", new XElement(a + "noFill"))),
            lines is null ? null : new XElement(p + "txBody", new XElement(a + "bodyPr", new XAttribute("wrap", "square"),
                    new XElement(a + "normAutofit")), new XElement(a + "lstStyle"),
                lines.Select(line => new XElement(a + "p",
                    bullets ? new XElement(a + "pPr", new XAttribute("marL", 355_600), new XAttribute("indent", -228_600),
                        new XElement(a + "spcAft", Value(a, "spcPts", 750)),
                        new XElement(a + "buChar", new XAttribute("char", "•"))) : null,
                    new XElement(a + "r", new XElement(a + "rPr", new XAttribute("lang", "en-US"), new XAttribute("sz", size),
                        new XAttribute("b", bold ? 1 : 0), Solid(color), new XElement(a + "latin", new XAttribute("typeface", "Aptos"))),
                        new XElement(a + "t", XmlText(line)))))));
    }

    private static XElement NonvisualName(int id, string name) =>
        new(Presentation + "cNvPr", new XAttribute("id", id), new XAttribute("name", name));

    private static XElement Coordinate(string name, string first, long firstValue, string second, long secondValue) =>
        new(Drawing + name, new XAttribute(first, firstValue), new XAttribute(second, secondValue));

    private static XElement BuildTheme()
    {
        var a = Drawing;
        (string Name, string Color)[] colors = [("dk1", "142949"), ("lt1", "FFFFFF"), ("dk2", "263A53"), ("lt2", "F4F7FA"),
            ("accent1", "2DA6A0"), ("accent2", "244D73"), ("accent3", "E7A84B"), ("accent4", "613F82"),
            ("accent5", "38768D"), ("accent6", "B75A62"), ("hlink", "115DB0"), ("folHlink", "6D468A")];
        return new XElement(a + "theme", new XAttribute("name", "Arcanum"),
            new XElement(a + "themeElements",
                new XElement(a + "clrScheme", new XAttribute("name", "Arcanum"),
                    colors.Select(pair => new XElement(a + pair.Name, DrawingColor(pair.Color)))),
                new XElement(a + "fontScheme", new XAttribute("name", "Aptos"), Font("majorFont"), Font("minorFont")),
                new XElement(a + "fmtScheme", new XAttribute("name", "Arcanum"),
                    new XElement(a + "fillStyleLst", Enumerable.Range(0, 3).Select(_ => ThemeFill())),
                    new XElement(a + "lnStyleLst", Enumerable.Range(0, 3).Select(_ => new XElement(a + "ln", ThemeFill()))),
                    new XElement(a + "effectStyleLst", Enumerable.Range(0, 3).Select(_ =>
                        new XElement(a + "effectStyle", new XElement(a + "effectLst")))),
                    new XElement(a + "bgFillStyleLst", Enumerable.Range(0, 3).Select(_ => ThemeFill())))));

        XElement Font(string kind) => new(a + kind,
            new XElement(a + "latin", new XAttribute("typeface", "Aptos")),
            new XElement(a + "ea", new XAttribute("typeface", "")),
            new XElement(a + "cs", new XAttribute("typeface", "")));
        XElement ThemeFill() => new(a + "solidFill", Value(a, "schemeClr", "phClr"));
    }
}

