using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>One row of the quick installer.</summary>
public sealed class AiInstallItem(AiComponent component) : INotifyPropertyChanged
{
    private AiState _state = AiState.Unknown;
    private bool _selected;
    private bool _busy, _failed, _locked;
    private double _mb = component.DownloadMb, _progress;

    public AiComponent Component { get; } = component;
    public string Name => Component.Name;
    public string What => Component.What;
    public string Group => Component.Group;

    public AiState State { get => _state; set { _state = value; Raise(null); } }
    /// <summary>MB still to download.</summary>
    public double Mb { get => _mb; set { _mb = value; Raise(null); } }
    public double Progress { get => _progress; set { _progress = value; Raise(); Raise(nameof(StateText)); } }
    public bool IsWorking { get => _busy; set { _busy = value; Raise(null); } }
    public bool Failed { get => _failed; set { _failed = value; Raise(null); } }
    /// <summary>An installation is running: the ticks stay as they are.</summary>
    public bool Locked { get => _locked; set { _locked = value; Raise(null); } }

    public bool IsInstalled => _state == AiState.Ok;
    public bool CanSelect => !IsInstalled && !_locked && _state != AiState.Unknown;
    public bool Selected { get => _selected; set { if (_selected == value) return; _selected = value; Raise(); SelectedChanged?.Invoke(this); } }
    public event Action<AiInstallItem>? SelectedChanged;

    public string SizeText => IsInstalled ? "" : AiInstallViewModel.Size(_mb);
    public string StateText => _busy ? $"{_progress:0} %" : _failed ? L.T("Falló") : _state switch
    {
        AiState.Ok => L.T("Instalado"), AiState.Missing => L.T("Falta"), AiState.Outdated => L.T("Desactualizado"), AiState.Broken => L.T("Incompleto"), _ => "…",
    };
    /// <summary>ok | bad | work | none: the colour of the state.</summary>
    public string Tone => _busy ? "work" : _failed || _state == AiState.Broken ? "bad" : _state == AiState.Ok ? "ok" : _state == AiState.Outdated ? "old" : "none";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>«Instalar la IA»: the engine, the models and the YouTube downloader in one go.</summary>
public sealed class AiInstallViewModel : INotifyPropertyChanged
{
    /// <summary>What it asks of the outside (the tests put their own).</summary>
    public sealed record Backend(Func<CancellationToken, Task<Dictionary<string, (AiState State, double Mb)>>> Check,
                                 Func<string, IProgress<VocalAiProgress>, IProgress<string>, CancellationToken, Task> Install,
                                 Func<CancellationToken, Task<string?>> Gpu, Func<long?> FreeBytes,
                                 Func<CancellationToken, Task<bool>> EngineWorks);

    private static readonly Backend Real = new(AiInstaller.CheckAsync, AiInstaller.InstallAsync, AiInstaller.GpuAsync, AiInstaller.FreeBytes,
        async ct => await VocalAiRunner.CheckAsync(ct) is { Ok: true } or { Missing.Count: 0 });

    private readonly Backend _do;
    private CancellationTokenSource? _cts;
    private bool _busy, _checking, _selecting;
    private double _progress;
    private string _status = "", _gpu = "", _log = "";
    private bool _noGpu;

    public AiInstallViewModel() : this(Real) { }

    public AiInstallViewModel(Backend backend)
    {
        _do = backend;
        foreach (var c in AiInstaller.Components)
        {
            var item = new AiInstallItem(c);
            item.SelectedChanged += OnSelected;
            Items.Add(item);
        }
        InstallCommand = new RelayCommand(() => _ = InstallAsync(), () => CanInstall);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy);
        RecheckCommand = new RelayCommand(() => _ = CheckAsync(keepSelection: true), () => !IsBusy && !_checking);
        RecommendedCommand = new RelayCommand(SelectRecommended, () => !IsBusy && !_checking);
        NoneCommand = new RelayCommand(() => Select(_ => false), () => !IsBusy && !_checking);
        Ready = CheckAsync(keepSelection: false);
    }

    /// <summary>The first look at what is installed.</summary>
    public Task Ready { get; }

    public ObservableCollection<AiInstallItem> Items { get; } = [];
    public ICommand InstallCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand RecheckCommand { get; }
    public ICommand RecommendedCommand { get; }
    public ICommand NoneCommand { get; }

    public bool IsBusy { get => _busy; private set { _busy = value; foreach (var i in Items) i.Locked = value; Raise(null); Refresh(); } }
    public double Progress { get => _progress; private set { _progress = value; Raise(); } }
    public string Status { get => _status; private set { _status = value; Raise(); } }
    public string GpuText { get => _gpu; private set { _gpu = value; Raise(); } }
    public bool NoGpu { get => _noGpu; private set { _noGpu = value; Raise(); } }
    public string Log { get => _log; private set { _log = value; Raise(); } }
    public string Folder => L.X("Se guarda en {0}", VocalAiEnvironment.AiRoot);
    /// <summary>MuScriptor asks for each user's Hugging Face account: it stays in its own window.</summary>
    public string ExtraNote => Edition.IsPublic ? "" : L.T("MuScriptor necesita tu cuenta de Hugging Face: se activa en «Generar batería, bajo, guitarra y teclado con IA».");
    public bool HasExtraNote => ExtraNote.Length > 0;

    private List<AiInstallItem> Chosen => Items.Where(i => i.Selected && !i.IsInstalled).ToList();
    public bool CanInstall => !IsBusy && !_checking && Chosen.Count > 0 && RoomProblem is null;
    public string InstallLabel => Chosen.Count > 0 && Chosen.All(i => i.Failed) ? L.T("Reintentar lo que falló")
        : Chosen.Count > 0 ? L.F($"Instalar ({Size(Chosen.Sum(i => i.Mb))})") : L.T("Instalar");

    /// <summary>Why it does not fit (null: it does).</summary>
    public string? RoomProblem
    {
        get
        {
            if (Chosen.Count == 0 || _do.FreeBytes() is not { } free) return null;
            // what goes for good adds up; the engine also needs room for its unpacked downloads
            double need = Chosen.Sum(i => i.Component.DiskMb * Math.Min(1.0, i.Mb / i.Component.DownloadMb)) + 500;
            return free / 1e6 >= need ? null : L.F($"No cabe: hacen falta unos {Size(need)} libres y quedan {Size(free / 1e6)}. Libera espacio o quita algo de la lista.");
        }
    }

    public string Summary
    {
        get
        {
            if (_checking) return L.T("Mirando qué está instalado…");
            if (IsBusy) return "";
            if (RoomProblem is { } p) return p;
            if (Items.All(i => i.IsInstalled)) return L.T("Todo está instalado: ya puedes generar.");
            if (Chosen.Count == 0) return L.T("Marca lo que quieras instalar.");
            var free = _do.FreeBytes() is { } f ? L.F($" Quedan {Size(f / 1e6)} libres en el disco.") : "";
            return L.F($"{Chosen.Count} por instalar, unos {Size(Chosen.Sum(i => i.Mb))} de descarga.{free}");
        }
    }

    public static string Size(double mb) => mb >= 1000 ? $"{mb / 1000:0.0} GB" : $"{Math.Max(1, mb):0} MB";

    // ── choosing ──────────────────────────────────────────────────────

    private AiInstallItem EngineItem => Items.First(i => i.Component.Id == AiInstaller.Engine);

    private void Select(Func<AiInstallItem, bool> which)
    {
        _selecting = true;
        foreach (var i in Items) i.Selected = !i.IsInstalled && which(i);
        _selecting = false;
        Refresh();
    }

    private void SelectRecommended() => Select(i => i.Component.Recommended);

    /// <summary>Nothing works without the engine: it goes with the rest.</summary>
    private void OnSelected(AiInstallItem item)
    {
        if (_selecting) return;
        var engine = EngineItem;
        _selecting = true;
        if (item != engine && item.Selected && !engine.IsInstalled) engine.Selected = true;
        if (item == engine && !engine.Selected && !engine.IsInstalled)
            foreach (var i in Items) i.Selected = false;
        _selecting = false;
        Refresh();
    }

    private void Refresh()
    {
        Raise(nameof(Summary)); Raise(nameof(InstallLabel)); Raise(nameof(CanInstall)); Raise(nameof(RoomProblem));
        foreach (var c in new[] { InstallCommand, CancelCommand, RecheckCommand, RecommendedCommand, NoneCommand }) (c as RelayCommand)?.RaiseCanExecuteChanged();
    }

    // ── checking ──────────────────────────────────────────────────────

    private async Task CheckAsync(bool keepSelection)
    {
        _checking = true;
        Refresh();
        try
        {
            var gpu = await _do.Gpu(CancellationToken.None);
            NoGpu = gpu is null;
            GpuText = gpu is null
                ? L.T("No se ha encontrado una tarjeta gráfica NVIDIA. La IA se puede instalar y funciona, pero con el procesador: cada canción puede tardar muchas veces más.")
                : L.X("Tarjeta gráfica: {0}", gpu);
            var states = await _do.Check(CancellationToken.None);
            foreach (var i in Items)
                if (states.TryGetValue(i.Component.Id, out var s)) { i.State = s.State; i.Mb = s.Mb; }
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex.Message);
            AppLog.Error("ai installer check", ex);
        }
        finally { _checking = false; }
        if (!keepSelection) SelectRecommended();
        else Select(i => i.Selected);
        if (EngineItem.IsInstalled) EngineChecked = VerifyEngineAsync();
    }

    /// <summary>The slow look (it loads every package): an engine that says it is installed but does not work is offered again.</summary>
    internal Task EngineChecked { get; private set; } = Task.CompletedTask;

    private async Task VerifyEngineAsync()
    {
        try { if (await _do.EngineWorks(CancellationToken.None) || IsBusy) return; }
        catch (Exception ex) { AppLog.Error("ai installer engine check", ex); return; }
        EngineItem.State = AiState.Broken;
        EngineItem.Mb = 300;                 // most of it is still in uv's cache
        EngineItem.Selected = true;
        AppendLog(L.T("El motor está instalado, pero le faltan paquetes: vuelve a instalarlo."));
        Refresh();
    }

    // ── installing ────────────────────────────────────────────────────

    /// <summary>Installs what is ticked, in order. One that fails does not stop the rest, except the engine.</summary>
    public async Task InstallAsync()
    {
        if (!CanInstall) return;
        var todo = Chosen;
        var weights = todo.ToDictionary(i => i, i => Math.Max(20, i.Mb));
        double total = weights.Values.Sum(), before = 0;
        var failed = new List<AiInstallItem>();
        _cts = new CancellationTokenSource();
        IsBusy = true;
        Progress = 0;
        foreach (var i in todo) i.Failed = false;
        bool cancelled = false;
        try
        {
            for (int n = 0; n < todo.Count; n++)
            {
                var item = todo[n];
                double start = before;
                item.Progress = 0;
                item.IsWorking = true;
                Status = L.F($"{n + 1} de {todo.Count} · {item.Name}");
                AppendLog("── " + item.Name);
                var progress = new Progress<VocalAiProgress>(p =>
                {
                    if (!item.IsWorking) return;            // a late report
                    item.Progress = p.Pct;
                    Progress = 100 * (start + weights[item] * p.Pct / 100) / total;
                    Status = L.F($"{todo.IndexOf(item) + 1} de {todo.Count} · {item.Name}: {p.Message}");
                });
                try
                {
                    await _do.Install(item.Component.Id, progress, new Progress<string>(AppendLog), _cts.Token);
                    item.State = AiState.Ok;
                    AppendLog(L.F($"{item.Name}: instalado."));
                }
                catch (Exception) when (_cts.IsCancellationRequested) { cancelled = true; }     // also what a killed process reports
                catch (Exception ex)
                {
                    item.Failed = true;
                    failed.Add(item);
                    AppendLog(L.F($"ERROR en {item.Name}: {ex.Message}"));
                    AppLog.Error("ai installer " + item.Component.Id, ex);
                }
                finally { item.IsWorking = false; }
                before += weights[item];
                Progress = 100 * before / total;
                if (cancelled) break;
                if (item.Failed && item == EngineItem) { AppendLog(L.T("Sin el motor no se puede instalar lo demás.")); break; }
            }
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            IsBusy = false;
        }
        await CheckAsync(keepSelection: true);
        Status = cancelled ? L.T("Instalación parada. Lo que ya estaba terminado se conserva; lo demás sigue marcado.")
            : failed.Count > 0 ? L.F($"No se pudo instalar: {string.Join(", ", failed.Select(i => i.Name))}. Pulsa «{InstallLabel}» o mira el registro.")
            : L.T("Instalación terminada.");
        if (cancelled) Progress = 0;
        AppendLog(Status);
        AiInstaller.RaiseChanged();
    }

    public void Cancel()
    {
        if (_cts is not { IsCancellationRequested: false } cts) return;
        Status = L.T("Parando…");
        cts.Cancel();
    }

    private void AppendLog(string line)
    {
        if (line.Contains("%|")) return;            // a console progress bar, several a second
        var text = _log + (_log.Length > 0 ? "\n" : "") + line;
        Log = text.Length > 60_000 ? text[^40_000..] : text;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
