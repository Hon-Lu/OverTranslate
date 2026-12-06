namespace OverTranslate.Services.Realtime;

/// <summary>
/// Which of a region's new lines are still being typed out, and are held back from translation
/// until they stop — one region's, and only its own reads.
/// </summary>
/// <remarks>
/// <para>A line typed out a character at a time — a game's dialogue, a subtitle revealed a word at a
/// time, a chat message drawn as it arrives — reads differently at every poll, and every reading
/// is a new line to translate: a request per poll, each answering half a sentence the reader has
/// no use for and some of them wrong. Measured on a prototype of the same rule (26 typed lines),
/// waiting for a line to stop changing cut the requests by 60–65%.</para>
///
/// <para>What is held is decided per line, and only from what that line did since the region's last
/// read, so nothing else waits:</para>
/// <list type="bullet">
/// <item>A line seen for the first time is sent at once. Whether it will grow cannot be told from
/// one reading, and text that arrives whole — a still page, a manga panel, the next subtitle, the
/// next chat message — is most of what is read; holding it would be a poll late every time.</item>
/// <item>A line that is the previous read's line with more typed after it
/// (<see cref="TextSimilarity.IsTypedOnFrom"/>) is held: it is being typed, and the next read will
/// have more.</item>
/// <item>A held line read the same again, or a region whose text has stopped changing since the read
/// (see <see cref="Settle"/>), is sent. That is the finished line, at most a poll after its last
/// character.</item>
/// <item>Nothing waits for ever: a line still growing <see cref="LongestHold"/> after it was last
/// sent is sent as it stands, so a long paragraph typed slowly still shows its progress.</item>
/// </list>
///
/// <para>Lines already translated, or with nothing in them to translate, are never held — they cost
/// nothing. So in a block where most lines are finished and one is being typed, the finished ones
/// are drawn as they are and only the one being typed waits.</para>
///
/// <para>While a line is held it shows the translation of what was last sent of it, if that has
/// come back (<see cref="Decision.ShownAs"/>), and is left as it is on screen otherwise.</para>
/// </remarks>
internal sealed class RealtimeTypingHold
{
    /// <summary>
    /// The longest a line still being typed goes without a request: a reader keeping pace with a
    /// long paragraph sees it translated this often rather than only at its end.
    /// </summary>
    public static readonly TimeSpan LongestHold = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// What one read's lines are to the hold: the ones held back, each with the line last sent in
    /// its place.
    /// </summary>
    /// <param name="ShownAs">
    /// Held line → the text whose translation stands in for it until it is sent: the reading of it
    /// last sent. Lines not in it are sent, or need no sending.
    /// </param>
    public readonly record struct Decision(IReadOnlyDictionary<string, string> ShownAs)
    {
        public static readonly Decision None = new(new Dictionary<string, string>());

        public bool Holds => ShownAs.Count > 0;

        public bool IsHeld(string text) => ShownAs.ContainsKey(text);
    }

    /// <param name="Started">When the line was last sent, or first seen; what <see cref="LongestHold"/> counts from.</param>
    /// <param name="Sent">The reading of the line last sent.</param>
    private readonly record struct Line(TimeSpan Started, string Sent);

    // The previous read's lines, by text.
    private Dictionary<string, Line> _previous = new(StringComparer.Ordinal);

    // When the oldest line now held was first held; null while nothing is.
    private TimeSpan? _holdingSince;

    /// <summary>Whether the last read left a line held.</summary>
    public bool Holding => _holdingSince is not null;

    /// <summary>How long a line has been held, as of <paramref name="now"/>; zero while none is.</summary>
    public TimeSpan HeldFor(TimeSpan now) => _holdingSince is { } since ? now - since : TimeSpan.Zero;

    /// <summary>Decides one read: which of its lines wait.</summary>
    /// <param name="lines">The read's lines in screen order, as the overlay will be handed them.</param>
    /// <param name="needsSending">
    /// Whether a line would be asked for if it went now — not translated yet and not left out.
    /// </param>
    /// <param name="now">Any steadily rising clock.</param>
    public Decision Decide(IReadOnlyList<string> lines, Func<string, bool> needsSending, TimeSpan now) =>
        Decide(lines, needsSending, now, settled: false);

    /// <summary>
    /// The same read again, decided as settled: the region's text has not changed since it was read,
    /// so every line of it is finished and nothing is held.
    /// </summary>
    public Decision Settle(IReadOnlyList<string> lines, Func<string, bool> needsSending, TimeSpan now) =>
        Decide(lines, needsSending, now, settled: true);

    /// <summary>Forgets every line, as when the region has been cleared or read afresh.</summary>
    public void Reset()
    {
        _previous = new Dictionary<string, Line>(StringComparer.Ordinal);
        _holdingSince = null;
    }

    private Decision Decide(
        IReadOnlyList<string> lines, Func<string, bool> needsSending, TimeSpan now, bool settled)
    {
        var next = new Dictionary<string, Line>(StringComparer.Ordinal);
        Dictionary<string, string>? held = null;

        foreach (var text in lines)
        {
            if (next.ContainsKey(text)) continue;

            // Already translated, or nothing to translate: costs nothing, waits for nothing.
            // Read the same as the read before: finished.
            if (settled || !needsSending(text) || _previous.ContainsKey(text) ||
                TypedOnFrom(text) is not { } earlier ||
                now - earlier.Started >= LongestHold)
            {
                next[text] = new Line(now, text);
                continue;
            }

            next[text] = earlier;
            (held ??= new Dictionary<string, string>(StringComparer.Ordinal))[text] = earlier.Sent;
        }

        _previous = next;
        _holdingSince = held is null ? null : _holdingSince ?? now;
        return held is null ? Decision.None : new Decision(held);
    }

    // The previous read's line this one is that line typed on from — the longest, if several are.
    private Line? TypedOnFrom(string text)
    {
        Line? found = null;
        var foundLength = -1;
        foreach (var (earlier, line) in _previous)
        {
            if (earlier.Length <= foundLength || !TextSimilarity.IsTypedOnFrom(text, earlier)) continue;
            found = line;
            foundLength = earlier.Length;
        }

        return found;
    }
}
