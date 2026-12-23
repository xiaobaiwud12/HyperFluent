using Microsoft.Win32;

namespace HyperFluent.ThinkBook;

internal static class ThinkBookModel
{
    internal static bool Matches(string? manufacturer, string? product, params string?[] names)
    {
        if (!string.Equals(manufacturer, "LENOVO", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(product, "21LF", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (string name in names.OfType<string>())
        {
            var model = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (model.ToUpperInvariant() is "THINKBOOK 14 G6+ AHP" or "THINKBOOK 14 G6+ IMH" or
                "THINKBOOK 16P G5 IRX" or "THINKBOOK 16P G6 IAX" or "THINKBOOK 16P G6 ADR" or
                "THINKBOOK 16 G8+ IPH") return true;
        }
        return false;
    }

    internal static bool IsMatch()
    {
        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return Matches(bios?.GetValue("SystemManufacturer") as string, bios?.GetValue("SystemProductName") as string,
            bios?.GetValue("SystemVersion") as string, bios?.GetValue("SystemFamily") as string);
    }
}
