namespace Diyokee {
    // Which parts of a track's tags a deck blurs under Settings.Playback.PrivacyMode. The point is
    // to play an obscure or hard to find record without anyone watching the screen reading its
    // name off it. Obscured rather than removed, so the deck still visibly has a track loaded and the text
    // keeps its shape; Components/PrivateText.razor does the drawing. Not a security boundary: the
    // real text is on the page, only unreadable at a glance, which is all this is for.
    //
    // Only the decks go through here. The browser deliberately shows everything: it is where the
    // DJ picks the next track.
    public static class TrackPrivacy {
        public readonly record struct Segment(string Text, bool Obscured);

        public static IReadOnlyList<Segment> Split(string? text, PrivacyModes mode) {
            if(string.IsNullOrEmpty(text)) return [];
            return mode switch {
                PrivacyModes.Full => [new(text, true)],
                PrivacyModes.Brackets => SplitBrackets(text),
                _ => [new(text, false)]
            };
        }

        // Everything between ( and ) or [ and ] is obscured; the brackets themselves stay clear,
        // so it still reads as "some mix of this track". Depth is counted across both kinds rather
        // than per kind, so nesting ("(Dub [Edit])") is obscured as one run and a mismatched tag
        // ("(Remix]") still closes, instead of either leaking the inner half of a name. An unclosed
        // bracket obscures everything after it: truncated tags are common, and the cut-off part is
        // precisely the part this mode exists to hide.
        private static List<Segment> SplitBrackets(string text) {
            var segments = new List<Segment>();
            int depth = 0;
            int start = 0;

            void Flush(int end, bool obscured) {
                if(end > start) segments.Add(new(text[start..end], obscured));
                start = end;
            }

            for(int i = 0; i < text.Length; i++) {
                char c = text[i];
                if(c == '(' || c == '[') {
                    if(depth == 0) Flush(i + 1, false);         // clear text up to and including the bracket
                    depth++;
                } else if((c == ')' || c == ']') && depth > 0) {
                    depth--;
                    if(depth == 0) Flush(i, true);              // the bracketed text, then the bracket starts the next clear run
                }
            }
            Flush(text.Length, depth > 0);

            return segments;
        }
    }
}
