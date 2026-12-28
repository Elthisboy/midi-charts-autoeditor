using System.Diagnostics;
using System.Windows;

namespace MidiLyricEditor.Services;

/// <summary>The guide on the web (web/src/content/docs/docs): each window opens its own page.</summary>
public static class WebHelp
{
    private const string Docs = "https://elthisboy.github.io/midi-charts-autoeditor/docs/";

    public const string Start = "introduccion";
    public const string InstallAi = "ia-instalar";
    public const string VocalAi = "ia-voz";
    public const string ChartAi = "ia-instrumentos";
    public const string FromUrl = "primera-cancion/#desde-un-enlace";

    public static string Url(string page) => Docs + page + (page.Contains('#') ? "" : "/");

    /// <summary>Opens a page in the default browser.</summary>
    public static void Open(string page)
    {
        try { Process.Start(new ProcessStartInfo(Url(page)) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex)
        {
            MessageBox.Show("No se pudo abrir el navegador: " + ex.Message + "\n\nLa guía está en:\n" + Url(page), "Guía de uso");
        }
    }
}
