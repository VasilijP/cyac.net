using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using CYAC.Port.Core.Data;

namespace CYAC.Port.Transform.Families.ExeTables;

/// <summary>
/// <c>exe/tables/cockpit_radio.json</c>: the five DGROUP pointer tables the wingmen's radio calls pick their phrases
/// from.  See <see cref="CockpitRadioTablesDto"/>.
/// </summary>
/// <remarks>
/// Every table is anchored by the instruction that indexes it, whose displacement operand is the table's DGROUP
/// offset — read from the image, never assumed — and its entry count is what the indexing code can reach:
/// <list type="bullet">
///   <item><description><c>nationality</c> <c>[0x2892]</c> × 10: <c>push word [bx+0x2892]</c> @<c>image@0x2202E</c> indexes the
///   first eight by the subject's type byte; the era pairs <c>mov si,0x289A/0x289E/0x28A2</c> @<c>image@0x21FF0/0x21FFB/0x22010</c>
///   with <c>rand &amp; 1</c> reach words 4–9, so the table runs to <c>0x28A6</c>, where " bombers at " begins.</description></item>
///   <item><description><c>hit_by_player</c> <c>[0x28C2]</c> × 4 (<c>push word [bx+0x28C2]</c> @<c>image@0x221C1</c>, <c>rand_bounded(3)</c>
///   reaches three); <c>bomber_under_fire</c> <c>[0x28C8]</c> × 8 (<c>mov si,[bx+0x28C8]</c> @<c>image@0x221F6</c>, <c>rand &amp; 7</c>);
///   <c>bomber_hit</c> <c>[0x28D8]</c> × 4 (@<c>image@0x22208</c>, <c>&amp; 3</c>); <c>fighter_hit</c> <c>[0x28E0]</c> × 4
///   (@<c>image@0x22220</c>, <c>&amp; 3</c>).  The first two overlap by one word (<c>0x28C8</c>), which the document keeps as
///   two tables and the re-encode writes twice with the same value.</description></item>
///   <item><description><c>bomber_last_words</c> <c>[0x2922]</c> × 4 (@<c>image@0x222E8</c>, <c>rand_bounded(4)</c>);
///   <c>german_last_words</c> <c>[0x29B6]</c> × 4 (@<c>image@0x2236B</c>); <c>fighter_last_words</c> <c>[0x29D2]</c> × 4
///   (<c>push word [bx+0x29D2]</c> @<c>image@0x2238E</c>).</description></item>
/// </list>
/// </remarks>
internal sealed class CockpitRadioExeTable : IExeTable
{
    private static readonly (string Name, string Role, int Entries, (int At, string What, byte[] Opcode)[] Anchors)[] Tables =
    [
        ("nationality", "how the observer's side names the enemy in a sighting call: words 0-7 by the subject's type byte (American, German, Korean, Vietnamese, Jerry, Jerry, NVAF, VC); words 4-5 the WWII pair, 6-7 the Vietnam pair, 8-9 the cold-war pair, each picked with rand & 1",
            10, [(0x2202E, "push word [bx+disp16]", [0xFF, 0xB7]), (0x21FF0, "mov si,imm16", [0xBE]), (0x21FFB, "mov si,imm16", [0xBE]), (0x22010, "mov si,imm16", [0xBE])]),
        ("hit_by_player", "a friendly hit by the player's own shot (rand_bounded(3) reaches the first three)",
            4, [(0x221C1, "push word [bx+disp16]", [0xFF, 0xB7])]),
        ("bomber_under_fire", "a friendly American bomber under fire (rand & 7)",
            8, [(0x221F6, "mov si,[bx+disp16]", [0x8B, 0xB7])]),
        ("bomber_hit", "a friendly bomber of any other nation hit, or an American one on the second roll (rand & 3)",
            4, [(0x22208, "mov si,[bx+disp16]", [0x8B, 0xB7])]),
        ("fighter_hit", "a friendly American fighter hit (rand & 3)",
            4, [(0x22220, "mov si,[bx+disp16]", [0x8B, 0xB7])]),
        ("bomber_last_words", "a friendly American bomber going down (rand_bounded(4))",
            4, [(0x222E8, "mov si,[bx+disp16]", [0x8B, 0xB7])]),
        ("german_last_words", "a friendly German fighter going down (rand_bounded(4))",
            4, [(0x2236B, "mov si,[bx+disp16]", [0x8B, 0xB7])]),
        ("fighter_last_words", "any other friendly fighter going down, the fallback (rand_bounded(4))",
            4, [(0x2238E, "push word [bx+disp16]", [0xFF, 0xB7])]),
    ];

    public string TreePath => CockpitRadioTablesDto.DataPath;

    public string Description =>
        "the cockpit radio's phrase pointer tables: which literal a wingman's hit, kill and sighting calls pick "
            + "for each roll of the dice";

    public ExeTableResult Forward(ReadOnlySpan<byte> image)
    {
        List<RadioPointerTableDto> tables = new List<RadioPointerTableDto>(Tables.Length);
        int words = 0;
        foreach ((string name, string role, int entries, (int At, string What, byte[] Opcode)[] anchors) in Tables)
        {
            int dgroup = -1;
            List<string> readAt = new List<string>(anchors.Length);
            foreach ((int at, string what, byte[] opcode) in anchors)
            {
                int operand = InstructionOperands.Word(image, at, what, opcode);
                readAt.Add(PortHex.Format(at, 5));
                if (dgroup < 0)
                {
                    dgroup = operand;
                }
                else if (operand < dgroup || operand >= dgroup + (entries * 2) || ((operand - dgroup) & 1) != 0)
                {
                    throw new InvalidDataException(
                        $"{name}: the anchor at image@0x{at:X5} indexes 0x{operand:X4}, outside the table at "
                            + $"DGROUP 0x{dgroup:X4} × {entries}");
                }
            }

            int at0 = ExeAddresses.Image(dgroup);
            List<RadioPointerDto> pointers = new List<RadioPointerDto>(entries);
            for (int i = 0; i < entries; i++)
            {
                ushort pointer = BinaryPrimitives.ReadUInt16LittleEndian(image[(at0 + (i * 2))..]);
                pointers.Add(new RadioPointerDto
                {
                    Dgroup = PortHex.Format(pointer),
                    Text = Literal(image, pointer, name, i),
                });
            }

            words += entries;
            tables.Add(new RadioPointerTableDto
            {
                Name = name,
                Role = role,
                Source = new DataSourceDto
                {
                    Image = PortHex.Format(at0, 5),
                    Dgroup = PortHex.Format(dgroup),
                    Bytes = entries * 2,
                    Entries = entries,
                    ElementType = "u16",
                },
                ReadAt = readAt,
                Pointers = pointers,
            });
        }

        CockpitRadioTablesDto dto = new CockpitRadioTablesDto
        {
            Format = CockpitRadioTablesDto.FormatTag,
            About =
                "The cockpit radio's phrase tables: DGROUP arrays of near pointers into the radio-chatter string "
                + "zone, read by engagement_cockpit_advisory_text_show @image@0x22161 (a friendly is hit), "
                + "engagement_cockpit_radio_text_emit @image@0x22269 (a friendly goes down) and the nationality "
                + "picker @image@0x21F9E of engagement_intercept_briefing_format_and_show @image@0x220B9 (a friendly "
                + "reports a sighting). Each table's address is the displacement of the instruction(s) at readAt; "
                + "the entry count is what the indexing code can reach. Two tables overlap by design (hit_by_player's "
                + "last word is bomber_under_fire's first; nationality's tail is what the era pairs index). text is a "
                + "reading aid joined from the image — exe/strings.json owns the words; editing dgroup re-points a "
                + "phrase, and --verify re-encodes the pointer words only.",
            Tables = tables,
        };

        return new ExeTableResult(
            JsonSerializer.SerializeToUtf8Bytes(dto, PortDataJsonContext.Readable.CockpitRadioTablesDto),
            0,
            $"cockpit_radio: {tables.Count} phrase pointer tables, {words} pointers");
    }

    public IReadOnlyList<ExeSlice> Inverse(ReadOnlySpan<byte> json)
    {
        CockpitRadioTablesDto dto = JsonSerializer.Deserialize(json, PortDataJsonContext.Readable.CockpitRadioTablesDto)
                                    ?? throw new InvalidDataException($"{CockpitRadioTablesDto.DataPath} is empty");
        List<ExeSlice> slices = new List<ExeSlice>();
        foreach (RadioPointerTableDto table in dto.Tables ?? [])
        {
            List<RadioPointerDto> pointers = table.Pointers
                ?? throw new InvalidDataException($"{table.Name}: no pointers");
            byte[] bytes = new byte[pointers.Count * 2];
            for (int i = 0; i < pointers.Count; i++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(
                    bytes.AsSpan(i * 2),
                    (ushort)PortHex.Parse(pointers[i].Dgroup ?? throw new InvalidDataException($"{table.Name}[{i}]: no dgroup")));
            }

            slices.Add(new ExeSlice(
                $"cockpit radio {table.Name}",
                PortHex.Parse(table.Source?.Image ?? throw new InvalidDataException($"{table.Name}: no source")),
                bytes));
        }

        return slices;
    }

    private static string Literal(ReadOnlySpan<byte> image, ushort dgroup, string table, int index)
    {
        int at = ExeAddresses.Image(dgroup);
        int end = at;
        while (end < image.Length && image[end] != 0 && end - at < 80)
        {
            end++;
        }

        if (end == at || end >= image.Length || image[end] != 0)
        {
            throw new InvalidDataException(
                $"{table}[{index}] points at DGROUP 0x{dgroup:X4}, which is not a NUL-terminated literal");
        }

        return Encoding.ASCII.GetString(image[at..end]);
    }
}
