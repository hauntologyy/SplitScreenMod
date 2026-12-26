using System.Collections.Generic;
using BmSDK;

namespace Etkramer.SplitScreen;

// Text handed to the game is copied into the game's own memory, and Origins' BmSDK never gives that memory back (2026-12-25
// audit). Anything that runs repeatedly must therefore use these:
//   GameText.Of("name")  a name or path passed to a menu/HUD call: made once and kept. Only for text the game reads; not for
//                        values returned to the game or stored in its objects, which it may change or free itself.
//   x.TakeText()         text a game FUNCTION returned: read, then freed. Not for properties, which the game still owns.
internal static class GameText
{
    private static readonly Dictionary<string, FString> s_kept = new();

    internal static int Kept => s_kept.Count;

    internal static FString Of(string text)
    {
        if (!s_kept.TryGetValue(text, out var kept))
        {
            kept = new FString(text);
            s_kept[text] = kept;
        }
        return kept;
    }

    internal static string TakeText(this FString returned)
    {
        var text = returned.ToString() ?? "";
        returned.Dispose();
        return text;
    }
}
