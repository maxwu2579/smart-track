using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace SmartTrack.ClientCore.Machine;

/// <summary>
/// A machine profile as an Excel workbook: sheet "Profile" with one row per item under the header row
/// (<see cref="Columns"/>), and a sheet "Help" explaining the columns. Written and read with the .xlsx format itself
/// (a zip of XML parts), so no Excel library is needed; a workbook saved again by Excel (shared strings, styles) reads too.
/// </summary>
public static class MachineProfileExcel
{
    public static readonly IReadOnlyList<string> Columns =
        ["Group", "Name", "Kind", "Address", "Type", "Scale", "Decimals", "Unit", "Texts", "Minimum", "Maximum", "Confirm", "Trigger", "Level", "Status", "Top bar", "In recipe"];

    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    private static readonly (string Column, string Text)[] Help =
    [
        ("Group", "A tab on the MACHINE page, like a screen of the HMI (rows with the same group are shown together, tabs in the order of "
            + "their first row; the page opens on the first). Our HMI template: Main, Setting, Setting 2 (the customer's own additions), "
            + "Counters, Auto axis, System. A group of alarms (with buttons such as ALARM RESET) has no tab: it is always shown on the right. "
            + "A name with \" / \" makes a framed panel inside a tab, like a box on an HMI screen: \"Auto axis / Vertical Axis\" is the "
            + "panel Vertical Axis of the tab Auto axis. Empty: a group by kind."),
        ("Name", "What the operator sees, like the HMI's caption."),
        ("Kind", "Value = a number shown (D). Setting = a number shown and changed by clicking its box (D). Reset = a number with a Reset button that writes 0 (D). "
            + "Switch = on/off (M). Button = a press: 1, held 0.3 s, then 0 (M). Hold = on only while held, a jog (M; released after 10 s at most). Alarm = red lamp listed only while on. Lamp = green lamp. "
            + "Recipe = the machine's recipe number (D), written with Load… and offered when the console's product changes; set its Trigger."),
        ("Address", "D100 register; D100.3 bit 3 of D100 (bits 0..F, for Alarm and Lamp); M12 relay; X10 / Y5 input / output, octal as on the FX5U; "
            + "SM400 special relay, SD210 special register (X, Y, SM and SD are read only)."),
        ("Type", "For D registers: Int16 (one register), Int32 (two registers, low first), Float (two registers, real number)."),
        ("Scale", "Shown value = PLC value × scale (1 when empty). Example: 0.1 for a timer counted in 0.1 s. From a Delta HMI: "
            + "gain ÷ 10^decimals (gain 0.558 with 1 decimal → 0.0558)."),
        ("Decimals", "Decimals shown (0..6)."),
        ("Unit", "Shown after the name, like s, mm, PPM: Product offset (mm)."),
        ("Texts", "Names for values: 0=Off;1=On or 0=Reject product;1=Stop machine. For a Value or a Switch."),
        ("Minimum / Maximum", "Allowed range of a Setting, in shown units. Empty: no limit beyond the register."),
        ("Confirm", "Yes: Smart Track asks before doing it (Setting, Reset, Switch, Button, Recipe). A Hold always asks once before jogging."),
        ("Trigger", "For a Setting or a Recipe: an M bit pressed after the value is written (FUKA: Recipe D251, Trigger M231). Empty: none."),
        ("Status", "For a Button: a bit read to show what the press started, like an HMI button reading another bit than it writes "
            + "(FUKA: HOME presses M200 and shows HOMING... while M50 is on; Texts 1=HOMING...). Empty: none."),
        ("Top bar", "Left or Right: the number is also shown in the bar above the tabs, on every tab (FUKA: the recipe on the left, "
            + "the speed in PPM on the right, large). Empty: only in its group."),
        ("In recipe", "Yes: a Setting kept in Smart Track's recipes (RECIPE on the MACHINE page: LOAD TO MAIN writes it, COPY keeps "
            + "the machine's value). For a machine without HMI; the profile then needs a Recipe row for the recipe number."),
        ("Level", "The password level needed to operate it, as on the HMI: USER1 (empty: no password), USER2, USER3, SUPERVISOR, ENGINEER, "
            + "ADMIN, DEVICE, SYSADMIN (or 0..7). The passwords are set in Settings › Machine link."),
    ];

    /// <summary>
    /// One row of each kind, for the template's Help sheet. Only there: on the Profile sheet, a template imported unchanged
    /// would give buttons that write to these addresses on a real machine.
    /// </summary>
    public static readonly IReadOnlyList<MachineItem> Examples =
    [
        new() { Group = "Operate", Name = "START", Kind = MachineItemKind.Switch, Address = "M10", Confirm = true },
        new() { Group = "Operate", Name = "ALARM RESET", Kind = MachineItemKind.Button, Address = "M20" },
        new() { Group = "Operate", Name = "JOG UP", Kind = MachineItemKind.Hold, Address = "M60" },
        new() { Group = "Settings", Name = "Speed setting", Kind = MachineItemKind.Setting, Address = "D200", Scale = 0.1, Decimals = 1, Unit = "m/min",
                Minimum = 0, Maximum = 60, Confirm = true },
        new() { Group = "Status", Name = "Speed", Kind = MachineItemKind.Value, Address = "D210", Scale = 0.1, Decimals = 1, Unit = "m/min" },
        new() { Group = "Status", Name = "Mode", Kind = MachineItemKind.Value, Address = "D212", Texts = "0=Manual;1=Auto" },
        new() { Group = "Counters", Name = "Product counter", Kind = MachineItemKind.Reset, Address = "D300", Type = MachineDataType.Int32, Confirm = true },
        new() { Group = "Recipe", Name = "Recipe to load", Kind = MachineItemKind.Recipe, Address = "D251", Minimum = 1, Confirm = true, Trigger = "M231" },
        new() { Group = "Alarms", Name = "Emergency stop pressed", Kind = MachineItemKind.Alarm, Address = "D100.0" },
        new() { Group = "Inputs (X)", Name = "Start button", Kind = MachineItemKind.Lamp, Address = "X10" },
    ];

    private static IReadOnlyList<object?> Row(MachineItem item) =>
    [
        item.Group, item.Name, item.Kind.ToString(), item.Address, item.IsBit ? "" : item.Type.ToString(),
        item.IsBit ? null : item.Scale, item.IsBit ? null : item.Decimals, item.Unit, item.Texts, item.Minimum, item.Maximum,
        item.Confirm ? "Yes" : "No", item.Trigger, MachineLevels.Name(item.Level), item.Status,
        item.Bar == MachineBarPlace.None ? "" : item.Bar.ToString(), item.InRecipe ? "Yes" : "",
    ];

    private static List<IReadOnlyList<object?>> HelpRows()
    {
        var help = new List<IReadOnlyList<object?>> { new object?[] { "Column", "Meaning" } };
        help.AddRange(Help.Select(line => (IReadOnlyList<object?>)new object?[] { line.Column, line.Text }));
        return help;
    }

    /// <summary>Writes <paramref name="profile"/> to <paramref name="path"/> (overwritten).</summary>
    public static void Write(MachineProfile profile, string path)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var rows = new List<IReadOnlyList<object?>> { Columns.Cast<object?>().ToList() };
        rows.AddRange(profile.Items.Select(Row));
        var help = HelpRows();
        help.Add([]);
        help.Add(["Profile", profile.Name]);
        Write(rows, help, path);
    }

    /// <summary>
    /// An empty profile to fill in (Settings › Machine profiles › Import): the Profile sheet holds only the column titles;
    /// the Help sheet explains the columns and shows one example row of each kind to copy.
    /// </summary>
    public static void WriteTemplate(string path)
    {
        var rows = new List<IReadOnlyList<object?>> { Columns.Cast<object?>().ToList() };
        var help = HelpRows();
        help.Add([]);
        help.Add(["How to use", "1. Fill the Profile sheet: one row per value, setting, switch, button, alarm or lamp of the machine (addresses from its PLC program)."]);
        help.Add(["", "2. Save the file under the machine's name, like FUKA MC3.xlsx: the file name becomes the profile name."]);
        help.Add(["", "3. In Smart Track: Settings › Machine profiles › Import, check the rows, Save profile; then choose it in Settings › Machine link."]);
        help.Add(["", "4. Check a few addresses with the read test in Settings › Machine link before allowing operating."]);
        help.Add([]);
        help.Add(["Examples", "One row of each kind. Copy the rows you need to the Profile sheet and change them: these addresses are only examples."]);
        help.Add(Columns.Cast<object?>().ToList());
        help.AddRange(Examples.Select(Row));
        Write(rows, help, path);
    }

    private static void Write(List<IReadOnlyList<object?>> rows, List<IReadOnlyList<object?>> help, string path)
    {
        var temporary = path + ".tmp";
        using (var file = File.Create(temporary))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            Part(zip, "[Content_Types].xml", new XDocument(new XElement((XNamespace)"http://schemas.openxmlformats.org/package/2006/content-types" + "Types",
                new XElement((XNamespace)"http://schemas.openxmlformats.org/package/2006/content-types" + "Default",
                    new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
                new XElement((XNamespace)"http://schemas.openxmlformats.org/package/2006/content-types" + "Default",
                    new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
                Override("/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"),
                Override("/xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"),
                Override("/xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"),
                Override("/xl/worksheets/sheet2.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"))));
            Part(zip, "_rels/.rels", Relationships(("rId1", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument", "xl/workbook.xml")));
            Part(zip, "xl/workbook.xml", new XDocument(new XElement(Main + "workbook", new XAttribute(XNamespace.Xmlns + "r", Rel),
                new XElement(Main + "sheets",
                    new XElement(Main + "sheet", new XAttribute("name", "Profile"), new XAttribute("sheetId", 1), new XAttribute(Rel + "id", "rId1")),
                    new XElement(Main + "sheet", new XAttribute("name", "Help"), new XAttribute("sheetId", 2), new XAttribute(Rel + "id", "rId2"))))));
            Part(zip, "xl/_rels/workbook.xml.rels", Relationships(
                ("rId1", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet", "worksheets/sheet1.xml"),
                ("rId2", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet", "worksheets/sheet2.xml"),
                ("rId3", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles", "styles.xml")));
            // Style 1: bold, for the header rows.
            Part(zip, "xl/styles.xml", new XDocument(new XElement(Main + "styleSheet",
                new XElement(Main + "fonts", new XAttribute("count", 2),
                    new XElement(Main + "font", new XElement(Main + "sz", new XAttribute("val", 11)), new XElement(Main + "name", new XAttribute("val", "Calibri"))),
                    new XElement(Main + "font", new XElement(Main + "b"), new XElement(Main + "sz", new XAttribute("val", 11)), new XElement(Main + "name", new XAttribute("val", "Calibri")))),
                new XElement(Main + "fills", new XAttribute("count", 2),
                    new XElement(Main + "fill", new XElement(Main + "patternFill", new XAttribute("patternType", "none"))),
                    new XElement(Main + "fill", new XElement(Main + "patternFill", new XAttribute("patternType", "gray125")))),
                new XElement(Main + "borders", new XAttribute("count", 1),
                    new XElement(Main + "border", new XElement(Main + "left"), new XElement(Main + "right"), new XElement(Main + "top"),
                        new XElement(Main + "bottom"), new XElement(Main + "diagonal"))),
                new XElement(Main + "cellStyleXfs", new XAttribute("count", 1), Xf(0, null)),
                new XElement(Main + "cellXfs", new XAttribute("count", 2), Xf(0, 0), Xf(1, 0, applyFont: true)),
                new XElement(Main + "cellStyles", new XAttribute("count", 1),
                    new XElement(Main + "cellStyle", new XAttribute("name", "Normal"), new XAttribute("xfId", 0), new XAttribute("builtinId", 0))))));
            Part(zip, "xl/worksheets/sheet1.xml", Sheet(rows, [18, 28, 10, 10, 9, 9, 9, 8, 40, 10, 10, 9, 10]));
            Part(zip, "xl/worksheets/sheet2.xml", Sheet(help, [20, 30, 10, 10, 9, 9, 9, 8, 30, 10, 10, 9, 10]));
        }

        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>
    /// Reads the items of the first sheet (or the sheet named "Profile"). The header row names the columns, in any order
    /// and case; Group, Name, Kind and Address are needed. Returns the items, or null with every problem found.
    /// </summary>
    public static (IReadOnlyList<MachineItem>? Items, IReadOnlyList<string> Problems) Read(string path)
    {
        List<List<string>> rows;
        try
        {
            rows = ReadRows(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
                                              or System.Xml.XmlException or KeyNotFoundException or FormatException)
        {
            return (null, ["The file is not an Excel workbook (.xlsx) that can be read. Close it in Excel and try again."]);
        }

        if (rows.Count == 0)
        {
            return (null, ["The sheet is empty."]);
        }

        var header = rows[0].Select(cell => cell.Trim()).ToList();
        int Column(string name) => header.FindIndex(cell => string.Equals(cell, name, StringComparison.OrdinalIgnoreCase));
        var missing = new[] { "Name", "Kind", "Address" }.Where(name => Column(name) < 0).ToList();
        if (missing.Count > 0)
        {
            return (null, [$"The first row must name the columns; missing: {string.Join(", ", missing)}. Export a profile to see the layout."]);
        }

        var items = new List<MachineItem>();
        var problems = new List<string>();
        for (var r = 1; r < rows.Count; r++)
        {
            var row = rows[r];
            string Cell(string name) => Column(name) is var index and >= 0 && index < row.Count ? row[index].Trim() : "";
            if (row.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            var line = $"Excel row {r + 1}";
            if (!Enum.TryParse<MachineItemKind>(Cell("Kind"), ignoreCase: true, out var kind) || !Enum.IsDefined(kind))
            {
                problems.Add($"{line}: Kind \"{Cell("Kind")}\" is not one of {string.Join(", ", Enum.GetNames<MachineItemKind>())}.");
                continue;
            }

            var type = MachineDataType.Int16;
            if (Cell("Type") is { Length: > 0 } typeText && (!Enum.TryParse(typeText, ignoreCase: true, out type) || !Enum.IsDefined(type)))
            {
                problems.Add($"{line}: Type \"{typeText}\" is not Int16, Int32 or Float.");
                continue;
            }

            double? Number(string name)
            {
                var text = Cell(name);
                if (text.Length == 0)
                {
                    return null;
                }

                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                {
                    return value;
                }

                problems.Add($"{line}: {name} \"{text}\" is not a number.");
                return null;
            }

            var confirm = Cell("Confirm").ToLowerInvariant() is "yes" or "y" or "true" or "1" or "是";
            if (MachineLevels.Parse(Cell("Level")) is not { } level)
            {
                problems.Add($"{line}: Level \"{Cell("Level")}\" is not one of {string.Join(", ", MachineLevels.Names)} (or 0..7).");
                continue;
            }

            var bar = MachineBarPlace.None;
            if (Cell("Top bar") is { Length: > 0 } barText && (!Enum.TryParse(barText, ignoreCase: true, out bar) || !Enum.IsDefined(bar)
                                                             || int.TryParse(barText, out _)))
            {
                problems.Add($"{line}: Top bar \"{barText}\" is not Left or Right (or empty).");
                continue;
            }

            var item = new MachineItem
            {
                Group = Cell("Group"), Name = Cell("Name"), Kind = kind, Address = Cell("Address").ToUpperInvariant(), Type = type,
                Scale = Number("Scale") ?? 1, Decimals = (int)Math.Round(Number("Decimals") ?? 0), Unit = Cell("Unit"), Texts = Cell("Texts"),
                Minimum = Number("Minimum"), Maximum = Number("Maximum"), Confirm = confirm, Trigger = Cell("Trigger").ToUpperInvariant(), Status = Cell("Status").ToUpperInvariant(),
                Level = level, Bar = bar, InRecipe = Cell("In recipe").ToLowerInvariant() is "yes" or "y" or "true" or "1" or "是",
            };
            problems.AddRange(MachineProfile.ItemProblems(item).Select(problem => $"{line}: {problem}"));
            items.Add(item);
        }

        if (items.Count > MachineProfile.MaxItems)
        {
            problems.Add($"A profile has at most {MachineProfile.MaxItems} rows.");
        }

        return problems.Count > 0 ? (null, problems) : (items, problems);
    }

    private static XElement Xf(int font, int? styleXf, bool applyFont = false) =>
        new(Main + "xf", new XAttribute("numFmtId", 0), new XAttribute("fontId", font), new XAttribute("fillId", 0), new XAttribute("borderId", 0),
            styleXf is { } xf ? new XAttribute("xfId", xf) : null, applyFont ? new XAttribute("applyFont", 1) : null);

    private static XElement Override(string part, string type) =>
        new((XNamespace)"http://schemas.openxmlformats.org/package/2006/content-types" + "Override",
            new XAttribute("PartName", part), new XAttribute("ContentType", type));

    private static XDocument Relationships(params (string Id, string Type, string Target)[] relationships) =>
        new(new XElement(PackageRel + "Relationships", relationships.Select(relationship => new XElement(PackageRel + "Relationship",
            new XAttribute("Id", relationship.Id), new XAttribute("Type", relationship.Type), new XAttribute("Target", relationship.Target)))));

    private static void Part(ZipArchive zip, string name, XDocument document)
    {
        using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        document.Save(stream);
    }

    private static XDocument Sheet(IReadOnlyList<IReadOnlyList<object?>> rows, int[] widths) =>
        new(new XElement(Main + "worksheet",
            new XElement(Main + "sheetViews", new XElement(Main + "sheetView", new XAttribute("workbookViewId", 0),
                new XElement(Main + "pane", new XAttribute("ySplit", 1), new XAttribute("topLeftCell", "A2"), new XAttribute("activePane", "bottomLeft"),
                    new XAttribute("state", "frozen")))),
            new XElement(Main + "cols", widths.Select((width, index) => new XElement(Main + "col", new XAttribute("min", index + 1),
                new XAttribute("max", index + 1), new XAttribute("width", width), new XAttribute("customWidth", 1)))),
            new XElement(Main + "sheetData", rows.Select((row, r) => new XElement(Main + "row", new XAttribute("r", r + 1),
                row.Select((value, c) => Cell(ColumnName(c) + (r + 1).ToString(CultureInfo.InvariantCulture), value, bold: r == 0))
                    .Where(cell => cell is not null))))));

    private static XElement? Cell(string reference, object? value, bool bold)
    {
        var style = bold ? new XAttribute("s", 1) : null;
        return value switch
        {
            null => null,
            double number => new XElement(Main + "c", new XAttribute("r", reference), style,
                new XElement(Main + "v", number.ToString("R", CultureInfo.InvariantCulture))),
            int number => new XElement(Main + "c", new XAttribute("r", reference), style,
                new XElement(Main + "v", number.ToString(CultureInfo.InvariantCulture))),
            _ when value.ToString() is not { Length: > 0 } text => null,
            _ => new XElement(Main + "c", new XAttribute("r", reference), new XAttribute("t", "inlineStr"), style,
                new XElement(Main + "is", new XElement(Main + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), value.ToString()))),
        };
    }

    private static string ColumnName(int index)
    {
        var name = "";
        for (var n = index + 1; n > 0; n = (n - 1) / 26)
        {
            name = (char)('A' + (n - 1) % 26) + name;
        }

        return name;
    }

    private static int ColumnIndex(string reference)
    {
        var index = 0;
        foreach (var letter in reference.TakeWhile(char.IsLetter))
        {
            index = index * 26 + (char.ToUpperInvariant(letter) - 'A' + 1);
        }

        return index - 1;
    }

    private static List<List<string>> ReadRows(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        XDocument Load(string name) => XDocument.Load((zip.GetEntry(name) ?? throw new KeyNotFoundException(name)).Open());

        var workbook = Load("xl/workbook.xml");
        var sheets = workbook.Descendants(Main + "sheet").ToList();
        var sheet = sheets.FirstOrDefault(element => string.Equals((string?)element.Attribute("name"), "Profile", StringComparison.OrdinalIgnoreCase))
                    ?? sheets.FirstOrDefault() ?? throw new KeyNotFoundException("sheet");
        var relationId = (string?)sheet.Attribute(Rel + "id") ?? throw new KeyNotFoundException("r:id");
        var target = Load("xl/_rels/workbook.xml.rels").Descendants(PackageRel + "Relationship")
            .First(element => (string?)element.Attribute("Id") == relationId).Attribute("Target")!.Value;
        var sheetPath = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;

        var shared = zip.GetEntry("xl/sharedStrings.xml") is { } sharedEntry
            ? XDocument.Load(sharedEntry.Open()).Root!.Elements(Main + "si")
                .Select(item => string.Concat(item.Descendants(Main + "t").Select(text => text.Value))).ToList()
            : [];

        var rows = new List<List<string>>();
        foreach (var row in Load(sheetPath).Descendants(Main + "row"))
        {
            var number = (int?)row.Attribute("r") ?? rows.Count + 1;
            while (rows.Count < number - 1)
            {
                rows.Add([]);
            }

            var cells = new List<string>();
            var next = 0;
            foreach (var cell in row.Elements(Main + "c"))
            {
                var index = (string?)cell.Attribute("r") is { } reference ? ColumnIndex(reference) : next;
                next = index + 1;
                var type = (string?)cell.Attribute("t");
                var raw = cell.Element(Main + "v")?.Value ?? "";
                var text = type switch
                {
                    "s" => int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at < shared.Count ? shared[at] : "",
                    "inlineStr" => string.Concat(cell.Descendants(Main + "t").Select(element => element.Value)),
                    "b" => raw == "1" ? "TRUE" : "FALSE",
                    _ => raw,
                };
                while (cells.Count < index)
                {
                    cells.Add("");
                }

                cells.Add(text);
            }

            rows.Add(cells);
        }

        return rows;
    }
}
