using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Workmate;

internal static class LegacyChineseEncoding
{
    [return: NotNullIfNotNull(nameof(value))]
    public static string? Repair(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var punctuationRepaired = RepairCommonPunctuation(value);
        var suspicious = 0;
        foreach (var ch in value)
        {
            if (ch > 255)
                return System.Text.RegularExpressions.Regex.Replace(punctuationRepaired,
                    "[\\u0080-\\u00ff]{4,}", match => Repair(match.Value) ?? match.Value);
            if (ch >= 128) suspicious++;
        }
        if (suspicious < 4) return punctuationRepaired;

        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var candidate = Encoding.GetEncoding("GB18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                .GetString(Encoding.Latin1.GetBytes(value));
            var chinese = candidate.Count(IsChinese);
            var minimumChinese = suspicious <= 8 ? 2 : 4;
            return chinese >= minimumChinese && chinese * 100 >= suspicious * 35 ? candidate : punctuationRepaired;
        }
        catch (DecoderFallbackException)
        {
            return punctuationRepaired;
        }
    }

    private static string RepairCommonPunctuation(string value) => value
        .Replace("£¨", "（").Replace("£©", "）").Replace("£¬", "，").Replace("£º", "：")
        .Replace("£»", "；").Replace("£¡", "！").Replace("£¿", "？").Replace("¡°", "“")
        .Replace("¡±", "”").Replace("¡¯", "’").Replace("¡¢", "、").Replace("¡£", "。")
        .Replace("¡¾", "【").Replace("¡¿", "】");

    private static bool IsChinese(char ch) =>
        ch is >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF';
}
