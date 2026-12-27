using System.Text.RegularExpressions;

namespace MidiLyricEditor.Services;

/// <summary>
/// Two builds of the same program. The public one (<c>-p:PublicEdition=true</c>, tools/build-public.ps1) has
/// its own name and leaves out MuScriptor, which needs each user's Hugging Face account.
/// </summary>
public static class Edition
{
#if PUBLIC_EDITION
    public static bool IsPublic => true;
    public static string AppName => "Midi Charts AutoEditor";
    public static string FolderName => "MidiChartsAutoEditor";
#else
    public static bool IsPublic => false;
    public static string AppName => "MIDI Lyric Editor";
    public static string FolderName => "MidiLyricEditor";
#endif

    /// <summary>The help text; the public edition's leaves out MuScriptor and says where its source is.</summary>
    public static string Help(string text)
    {
        if (!IsPublic) return text;
        text = Regex.Replace(text.Replace("\r\n", "\n"), @", o el de MuScriptor si eliges\n.*?se avisa en el registro\.", ".", RegexOptions.Singleline);
        return text.TrimEnd() + "\n\n" + """
            Midi Charts AutoEditor es software libre (AGPL-3.0), sin garantía. Código, versiones y
            licencia: https://github.com/Elthisboy/midi-charts-autoeditor
            Built with Autochart: https://github.com/dvar0/autochart
            """.Replace("\r\n", "\n");
    }
}
