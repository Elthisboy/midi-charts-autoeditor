using System.Windows;

namespace MidiLyricEditor.Services;

/// <summary>
/// Two builds of the same program. The personal one has everything. The public one
/// (<c>dotnet publish -p:PublicEdition=true</c>, tools/build-public.ps1) leaves out what may not be
/// handed out: the models trained on the library, MuScriptor, the lead / backing separator (its licence
/// is unknown, and with it the AI harmonies) and the downloads from YouTube / Spotify.
/// </summary>
public static class Edition
{
#if PUBLIC_EDITION
    public static bool IsPublic => true;
    public static string AppName => "Midi Charts AutoEditor";
#else
    public static bool IsPublic => false;
    public static string AppName => "MIDI Lyric Editor";
#endif

    /// <summary>For XAML: what only the personal edition shows.</summary>
    public static Visibility PersonalOnly => IsPublic ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>The help text without the paragraphs about what this edition does not have.</summary>
    public static string Help(string text)
    {
        if (!IsPublic) return text;
        string[] gone = ["Modelo propio (motor", "MuScriptor", "Fretformer 3 (motor recomendado", "Si editas el Expert a mano"];
        var kept = text.Replace("\r\n", "\n").Split("\n\n").Where(p => !gone.Any(p.Contains)).ToList();
        kept.Add("""
            Fretformer 3 (motor recomendado de guitarra, bajo y batería): escucha la canción entera y
            escribe la parte. Necesita Node.js; la primera vez descarga sus modelos (≈ 600–700 MB por
            instrumento) o usa los de Autochart si está instalado. Solo para uso no comercial.
            Built with Autochart: https://github.com/dvar0/autochart
            Si no puede correr, se usa el motor anterior (STRUM) y se avisa en el registro.

            Si editas el Expert a mano, Hard, Medium y Easy se quedan atrás: el botón «⇣ H/M/E desde X»
            del editor de instrumentos las rehace a partir del Expert, con menos notas, menos colores y
            acordes más pequeños.

            Midi Charts AutoEditor es software libre (AGPL-3.0), sin garantía. Código, versiones y
            licencia: https://github.com/Elthisboy/midi-charts-autoeditor
            """.Replace("\r\n", "\n"));
        return string.Join("\n\n", kept);
    }
}
