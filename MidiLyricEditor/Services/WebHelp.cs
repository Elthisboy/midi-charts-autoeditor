using System.Diagnostics;
using System.Windows;

namespace MidiLyricEditor.Services;

/// <summary>The guide on the web (web/src/content/docs/docs): each window opens its own page.</summary>
public static class WebHelp
{
    private const string Site = "https://elthisboy.github.io/midi-charts-autoeditor/";

    public const string Start = "introduccion";
    public const string InstallAi = "ia-instalar";
    public const string VocalAi = "ia-voz";
    public const string ChartAi = "ia-instrumentos";
    public static string FromUrl => "primera-cancion/#" + (L.IsEnglish ? "from-a-link" : "desde-un-enlace");

    public static string Url(string page) => Site + (L.IsEnglish ? "en/docs/" : "docs/") + page + (page.Contains('#') ? "" : "/");

    /// <summary>Opens a page in the default browser.</summary>
    public static void Open(string page)
    {
        try { Process.Start(new ProcessStartInfo(Url(page)) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex)
        {
            MessageBox.Show(L.X("No se pudo abrir el navegador: {0}\n\nLa guía está en:\n{1}", ex.Message, Url(page)), L.T("Guía de uso"));
        }
    }
}
