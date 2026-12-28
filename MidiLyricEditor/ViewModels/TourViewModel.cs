using System.ComponentModel;
using System.Windows.Input;
using MidiLyricEditor.Services;

namespace MidiLyricEditor.ViewModels;

public sealed record TourLine(string What, string Where);

/// <param name="Icon">Segoe MDL2 glyph.</param>
/// <param name="ActionText">A button that does the step's thing now; null = none.</param>
public sealed record TourStep(string Icon, string Title, string Text, IReadOnlyList<TourLine> Lines, string? ActionText = null, Action? Action = null);

/// <summary>The short tour shown when the program opens, until the user ticks «No volver a mostrar».</summary>
public sealed class TourViewModel : INotifyPropertyChanged
{
    private int _index;

    public TourViewModel(Action installAi, Action openGuide)
    {
        Steps =
        [
            new("\uE838", "Empieza por una canción",
                "Elige una de estas formas. Están en la pantalla de inicio y en el menú Archivo.",
                [
                    new("Ya tienes la canción", "Abrir carpeta de canción (Ctrl+O), o arrástrala a la ventana"),
                    new("Solo tienes el audio", "Nueva canción desde un audio (Ctrl+N)"),
                    new("Tienes un enlace", "Crear desde YouTube o Spotify (necesita la IA)"),
                ]),
            new("\uE896", "Genera un borrador con la IA",
                "Es opcional: sirve si a la canción le faltan voces o instrumentos. La IA se instala una sola vez.",
                [
                    new("Instalar", "IA → Instalar la IA"),
                    new("Voz y letra", "IA → Generar la voz con IA (Ctrl+Shift+G)"),
                    new("Instrumentos", "IA → Generar batería, bajo, guitarra y teclado (Ctrl+Shift+B)"),
                ],
                "Instalar la IA…", installAi),
            new("\uE70F", "Corrige lo que haga falta",
                "La IA se equivoca: escucha la canción con Espacio y arregla lo que no cuadre.",
                [
                    new("Letra", "Voces → Letra por frases (Ctrl+L)"),
                    new("Notas de voz", "Voces → Editor de voces (Ctrl+M)"),
                    new("Instrumentos", "Instrumentos → Editor de instrumentos (Ctrl+E)"),
                ]),
            new("\uE74E", "Revisa y guarda",
                "La revisión encuentra lo que el juego no aceptaría y arregla lo que puede.",
                [
                    new("Revisar", "Voces → Revisar las voces, e Instrumentos → Revisar los instrumentos"),
                    new("Guardar", "Archivo → Guardar (Ctrl+S): cambia la canción abierta"),
                    new("Exportar", "Archivo → Exportar canción (Ctrl+Shift+E): crea una carpeta nueva lista para YARG o Clone Hero"),
                ]),
            new("\uE897", "Si te pierdes",
                "Todo esto está en el menú Ayuda.",
                [
                    new("Guía de uso", "Cada función explicada, en la web"),
                    new("Atajos de teclado", "F1"),
                    new("Mini recorrido", "Vuelve a abrir esta ventana"),
                ],
                "Abrir la guía", openGuide),
        ];
        NextCommand = new RelayCommand(Next);
        BackCommand = new RelayCommand(() => Go(_index - 1), () => CanGoBack);
        ActionCommand = new RelayCommand(() => Step.Action?.Invoke());
    }

    /// <summary>
    /// At startup: only when the program was opened by itself. With an argument it is opening a song, or has
    /// just been updated (<see cref="AppUpdater.UpdatedArg"/>), and the tour would be in the way.
    /// </summary>
    public static bool ShowsAtStart(IReadOnlyCollection<string> args) => args.Count == 0 && AppSettings.ShowTour;

    public IReadOnlyList<TourStep> Steps { get; }
    public TourStep Step => Steps[_index];
    public int Index => _index;
    public string Position => $"{_index + 1} de {Steps.Count}";
    public bool CanGoBack => _index > 0;
    public bool IsLast => _index == Steps.Count - 1;
    public string NextText => IsLast ? "_Terminar" : "_Siguiente";
    public bool HasAction => Step.Action is not null;

    /// <summary>Saved at once, so it counts however the window is closed.</summary>
    public bool DontShowAgain { get => !AppSettings.ShowTour; set { AppSettings.ShowTour = !value; Raise(nameof(DontShowAgain)); } }

    public ICommand NextCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand ActionCommand { get; }

    public event Action? Finished;
    public event PropertyChangedEventHandler? PropertyChanged;

    private void Next()
    {
        if (IsLast) Finished?.Invoke();
        else Go(_index + 1);
    }

    private void Go(int index)
    {
        if (index < 0 || index >= Steps.Count) return;
        _index = index;
        Raise("");
        CommandManager.InvalidateRequerySuggested();
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
