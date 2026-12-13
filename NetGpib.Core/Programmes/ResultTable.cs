namespace NetGpib.Core.Programmes;

// How good a result is, for its colour and icon. None: just a value.
public enum ResultGrade
{
    None,
    Good,
    Fair,
    Poor,
    Bad,
}

// One cell: how it reads, the number behind it (for exports), how good it is, and optionally a
// bar - a fraction where 1 is the limit it's judged against (drawn full, more spills over).
public sealed record ResultCell(string Text, double? Number = null, ResultGrade Grade = ResultGrade.None, double? Bar = null)
{
    public static readonly ResultCell Empty = new("");

    public static implicit operator ResultCell(string text) => new(text);
}

public sealed record ResultColumn(string Header, string? Unit = null);

// A phase's results as a table, for results that are the same few quantities at many points.
// Key identifies it within its phase, so a phase can update a table as it goes.
public sealed record ResultTable(string Key, string Title, IReadOnlyList<ResultColumn> Columns,
    IReadOnlyList<IReadOnlyList<ResultCell>> Rows, string? Note = null);
