using System.Text;

namespace Browsingway;

/// <summary>The game's UI font has no emoji, so titles shown in the browser's own controls would turn into boxes. This removes them.</summary>
internal static class TextCleaner
{
	public static string ForGameFont(string text)
	{
		if (text.Length == 0) { return text; }

		var result = new StringBuilder(text.Length);
		foreach (Rune rune in text.EnumerateRunes())
		{
			int c = rune.Value;
			bool blank = c is 0x3164 or 0x115F or 0x1160 or 0xFFA0 or 0x2800 or 0x3000 or 0x17B4 or 0x17B5 or 0x180E or (>= 0x2000 and <= 0x200B) or 0x202F or 0x205F;
			bool emoji = c is >= 0x1F000 and <= 0x1FAFF
				or >= 0x2190 and <= 0x21FF
				or >= 0x2300 and <= 0x23FF
				or >= 0x2460 and <= 0x24FF
				or >= 0x25A0 and <= 0x27BF
				or >= 0x2900 and <= 0x297F
				or >= 0x2B00 and <= 0x2BFF
				or 0x203C or 0x2049 or 0x20E3 or 0x3030 or 0x303D or 0x3297 or 0x3299
				or 0xFE0F or 0x200D or >= 0xE0020 and <= 0xE007F;
			if (blank) { result.Append(' '); }
			else if (!emoji) { result.Append(rune.ToString()); }
		}

		// Collapse the gaps that removing things leaves behind.
		return string.Join(' ', result.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
	}
}
