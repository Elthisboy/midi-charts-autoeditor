using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Input;
using MidiLyricEditor.Models;
using MidiLyricEditor.Services;
using MidiLyricEditor.Services.VocalAi;

namespace MidiLyricEditor.ViewModels;

/// <summary>
/// "Generar instrumentos con IA": drives <see cref="ChartAiRunner"/> (STRUM + Basic Pitch) on the
/// loaded song's stems and puts the result into PART DRUMS / BASS / GUITAR / KEYS (all four difficulties).
/// </summary>
public sealed class ChartAiViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _main;
    private readonly string? _workDir;
    private readonly List<string> _drumsStems;
    private readonly List<string> _bassStems;
    private readonly List<string> _guitarStems;
    private readonly List<string> _keysStems;
    private readonly List<string> _mix;
    private CancellationTokenSource? _cts;
    private ChartAiResult? _result;
    private bool _drums = true;
    private bool _bass = true;
    private bool _guitar = true;
    private bool _keys;
    private bool _starPower = true;
    private bool _completeExpert = true;
    private bool _structure = true;
    private bool _writeSections = true;
    private bool _guitarFill = true;
    private string _guitarEngine = AppSettings.GuitarEngine;
    private string _drumEngine = AppSettings.DrumEngine;
    private string _bassEngine = AppSettings.BassEngine;
    private MuScriptorStatus? _ms;       // what MuScriptor still needs (null = not checked yet)
    private bool _msBusy;                // checking or connecting the Hugging Face account
    private bool _slides;
    private string _solos = "";
    private bool _isBusy;
    private bool _thenVoice;      // after importing, carry on with «Generar voz con IA»
    private bool _autoPending;    // generate + import asked while the environment check was still running
    private bool _checked;        // the environment check already ran once
    private bool _isInstalling;
    private bool _envReady;
    private bool _modelsReady;
    private string _envStatus = L.T("Comprobando el entorno…");
    private string _modelsStatus = "";
    private string _stageText = "";
    private double _progress;
    private readonly StringBuilder _log = new();

    public ChartAiViewModel(MainViewModel main)
    {
        _main = main;
        var midi = main.LoadedFilePath;
        _workDir = midi is null ? null : VocalAiRunner.WorkDirFor(midi);
        var audio = main.LoadedAudioPaths;
        _drumsStems = ChartAiRunner.StemsFor(InstrumentType.Drums, audio);
        _bassStems = ChartAiRunner.StemsFor(InstrumentType.Bass, audio);
        _guitarStems = ChartAiRunner.StemsFor(InstrumentType.Guitar, audio);
        _keysStems = ChartAiRunner.StemsFor(InstrumentType.Keys, audio);
        _keys = _keysStems.Count > 0;      // keys only by default when the song ships a keys stem
        // everything that sounds at once: the mix for Demucs when a stem is missing
        _mix = audio.Where(p => !VocalAiRunner.IsSilent(p)).ToList();
        if (_mix.Count > 1)
        {
            // stems + song.ogg: the song file is the backing without the stems, so keep all of them
            _mix = _mix.Where(p => !Path.GetFileNameWithoutExtension(p).Equals("preview", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        InstallCommand  = new RelayCommand(() => _ = InstallEngineAsync(), () => !IsBusy && !_isInstalling && VocalAiEnvironment.HasTools);
        DownloadCommand = new RelayCommand(() => _ = DownloadModelsAsync(), () => EnvReady && !ModelsReady && !IsBusy);
        GenerateCommand = new RelayCommand(() => _ = GenerateAsync(), () => CanGenerate);
        GenerateImportCommand = new RelayCommand(() => StartAuto(), () => CanGenerate);
        CancelCommand   = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        ImportCommand   = new RelayCommand(Import, () => HasResult && !IsBusy);
        RecheckMuScriptorCommand = new RelayCommand(() => _ = RefreshMuScriptorAsync(), () => EnvReady && !_msBusy && !IsBusy);
        _ = CheckAsync();
    }

    public ICommand InstallCommand { get; }
    public ICommand DownloadCommand { get; }
    public ICommand GenerateCommand { get; }
    /// <summary>«Generar e importar»: generate and put the notes in the chart without a second click.</summary>
    public ICommand GenerateImportCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand ImportCommand { get; }
    /// <summary>Asks Hugging Face again (after accepting the licence in the browser).</summary>
    public ICommand RecheckMuScriptorCommand { get; }
    public event Action? Imported;
    /// <summary>The notes are already in the chart and <see cref="ThenVoice"/> is on: open «Generar voz con IA».</summary>
    public event Action? ContinueToVocals;

    /// <summary>After importing, carry on with the voice («Generación rápida» from the main window ticks it).</summary>
    public bool ThenVoice { get => _thenVoice; set { _thenVoice = value; OnPropertyChanged(); } }

    // ── options ───────────────────────────────────────────────────────

    public bool Drums { get => _drums; set { _drums = value; PartChanged(); } }
    public bool Bass { get => _bass; set { _bass = value; PartChanged(); } }
    public bool Guitar { get => _guitar; set { _guitar = value; PartChanged(); } }
    public bool Keys { get => _keys; set { _keys = value; PartChanged(); } }

    private void PartChanged([CallerMemberName] string? name = null)
    {
        OnPropertyChanged(name);
        OnPropertyChanged(name + "On");
        ExistingChanged();
        OnPropertyChanged(nameof(GenerateHint));
        Raise();
    }

    // each instrument card's options are live only while the instrument is ticked
    public bool DrumsOn => _drums && IsEditable;
    public bool BassOn => _bass && IsEditable;
    public bool GuitarOn => _guitar && IsEditable;
    public bool KeysOn => _keys && IsEditable;

    // ── engines ───────────────────────────────────────────────────────

    public IReadOnlyList<EngineOption> BassEngineOptions => BassEngines.Options;
    public IReadOnlyList<EngineOption> GuitarEngineOptions => GuitarEngines.Options;
    public IReadOnlyList<EngineOption> DrumEngineOptions => DrumEngines.Options;

    /// <summary>Who writes the drums (remembered between songs).</summary>
    public string DrumEngine
    {
        get => _drumEngine;
        set
        {
            _drumEngine = DrumEngines.Normalize(value);
            AppSettings.DrumEngine = _drumEngine;
            OnPropertyChanged(); OnPropertyChanged(nameof(DrumEngineHint)); OnPropertyChanged(nameof(GenerateHint));
        }
    }
    public string DrumEngineHint => DrumEngines.Options.First(o => o.Key == _drumEngine).Hint;

    /// <summary>Who hears the bass (remembered between songs).</summary>
    public string BassEngine
    {
        get => _bassEngine;
        set
        {
            _bassEngine = BassEngines.Normalize(value);
            AppSettings.BassEngine = _bassEngine;
            OnPropertyChanged(); OnPropertyChanged(nameof(BassEngineHint)); OnPropertyChanged(nameof(IsMuScriptor));
            OnPropertyChanged(nameof(GenerateHint));
            MuScriptorChanged();
            if (IsMuScriptor && _ms is null && EnvReady && !_msBusy) _ = RefreshMuScriptorAsync();
        }
    }
    public string BassEngineHint => BassEngines.Options.First(o => o.Key == _bassEngine).Hint;

    /// <summary>Who writes the guitar (remembered between songs).</summary>
    public string GuitarEngine
    {
        get => _guitarEngine;
        set
        {
            _guitarEngine = GuitarEngines.Normalize(value);
            AppSettings.GuitarEngine = _guitarEngine;
            OnPropertyChanged(); OnPropertyChanged(nameof(GuitarEngineHint)); OnPropertyChanged(nameof(GenerateHint));
        }
    }
    public string GuitarEngineHint => GuitarEngines.Options.First(o => o.Key == _guitarEngine).Hint;

    /// <summary>The own charter model runs (MERT, ≈ 380 MB the first time).</summary>
    private bool UsesCharter => (_drums && (_drumEngine is DrumEngines.Charter or DrumEngines.Fusion)) || (_bass && _bassEngine is not (BassEngines.Ours or BassEngines.Fretformer3))
                                || (_guitar && _guitarEngine == GuitarEngines.Charter);

    /// <summary>Fretformer 3 (Autochart) writes a part, or the guitar's chords.</summary>
    private bool UsesFretformer3 => (_guitar && GuitarEngines.UsesFretformer(_guitarEngine)) || (_drums && DrumEngines.UsesFretformer(_drumEngine))
                                    || (_bass && BassEngines.UsesFretformer(_bassEngine));

    // ── MuScriptor: Hugging Face account and weights ─────────────────

    public bool IsMuScriptor => BassEngines.IsMuScriptor(_bassEngine);
    private string MsSize => BassEngines.Size(_bassEngine);
    private string MsAccess => _ms?.Access.GetValueOrDefault(MsSize) ?? "";
    public string MsLicenceUrl => BassEngines.LicenceUrl(MsSize);
    public string MsTokensUrl => BassEngines.TokensUrl;

    /// <summary>The account box (licence link + token) shows while MuScriptor cannot download its model.</summary>
    public bool MsNeedsAccount => IsMuScriptor && _ms is { Error: null } && MsAccess is "login" or "licence";
    public bool MsBusy => _msBusy;

    public string MsStatusText
    {
        get
        {
            if (!IsMuScriptor) return "";
            if (!EnvReady) return L.T("MuScriptor: instala primero el motor de IA (arriba).");
            if (_msBusy) return L.T("MuScriptor: comprobando la cuenta de Hugging Face…");
            if (_ms is null) return "";
            if (_ms.Error is not null) return L.X("MuScriptor: no se pudo comprobar ({0}). Se usará el bajo propio si no puede correr.", _ms.Error);
            string who = _ms.User is { Length: > 0 } u ? L.F($" (cuenta «{u}»)") : "";
            return MsAccess switch
            {
                "ok" when _ms.Downloaded(MsSize) => L.F($"MuScriptor {MsSize}: listo, el modelo ya está descargado{who}."),
                "ok" => L.F($"MuScriptor {MsSize}: cuenta conectada{who}; el modelo se descarga la primera vez que generes."),
                "licence" => L.F($"Tu cuenta de Hugging Face{who} todavía no aceptó la licencia de MuScriptor {MsSize}: acéptala (gratis) y pulsa «Comprobar»."),
                "offline" => L.T("MuScriptor: no se pudo hablar con Hugging Face (¿sin internet?). Al generar se usará el bajo propio si no puede descargar el modelo."),
                _ => L.T("MuScriptor necesita una cuenta gratuita de Hugging Face: 1) acepta la licencia del modelo, 2) crea un token de lectura y pégalo aquí. Solo una vez; el token se guarda en la carpeta del motor de IA."),
            };
        }
    }

    private void MuScriptorChanged()
    {
        OnPropertyChanged(nameof(MsStatusText)); OnPropertyChanged(nameof(MsNeedsAccount)); OnPropertyChanged(nameof(MsBusy));
        OnPropertyChanged(nameof(MsLicenceUrl));
        (RecheckMuScriptorCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private async Task RefreshMuScriptorAsync()
    {
        if (!EnvReady) { MuScriptorChanged(); return; }
        _msBusy = true; MuScriptorChanged();
        try { _ms = await ChartAiRunner.MuScriptorStatusAsync(CancellationToken.None); }
        catch (Exception ex) { _ms = new MuScriptorStatus { Error = ex.Message }; }
        finally { _msBusy = false; MuScriptorChanged(); }
    }

    /// <summary>Saves the user's Hugging Face token (from the password box) and checks the licence again.</summary>
    public async Task ConnectHuggingFaceAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || _msBusy || !EnvReady) return;
        _msBusy = true; MuScriptorChanged();
        try
        {
            _ms = await ChartAiRunner.MuScriptorLoginAsync(token, CancellationToken.None);
            AppendLog(L.F($"Hugging Face: cuenta «{_ms.User}» conectada para MuScriptor."));
            var fresh = await ChartAiRunner.MuScriptorStatusAsync(CancellationToken.None);
            if (fresh.Error is null) { fresh.User = _ms.User; _ms = fresh; }
        }
        catch (Exception ex)
        {
            AppendLog("Hugging Face: " + ex.Message);
            StageText = L.X("Hugging Face no aceptó el token: {0}", ex.Message);
        }
        finally { _msBusy = false; MuScriptorChanged(); }
    }

    /// <summary>What «Generar» will take, in time, with the engines chosen.</summary>
    public string GenerateHint
    {
        get
        {
            var parts = new List<string> { L.T("≈ 1–4 min con GPU") };
            if (UsesCharter) parts.Add(L.T("+ ≈ 30 s del modelo propio"));
            if (_bass && IsMuScriptor) parts.Add(MsSize == "large" ? L.T("+ 5–30 min de MuScriptor large") : L.T("+ 2–3 min de MuScriptor"));
            if (UsesFretformer3) parts.Add(L.T("+ ≈ 20–45 s de Fretformer 3 por instrumento"));
            return L.X("Separa las pistas si hace falta y transcribe los instrumentos marcados ({0})", string.Join(" ", parts));
        }
    }
    public bool HasAudio => _mix.Count > 0;
    /// <summary>After importing: star power phrases every 20–30 s, solo sections (guitar) and activation fills (drums) on the generated parts.</summary>
    public bool StarPower { get => _starPower; set { _starPower = value; OnPropertyChanged(); } }

    /// <summary>Read the song map and chart with it: the riff the same every time it comes round, parts
    /// of the same kind charted alike, and the arcade guitar choosing who leads per section.</summary>
    public bool Structure
    {
        get => _structure;
        set { _structure = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanWriteSections)); }
    }

    /// <summary>Also leave the sections in the chart as practice sections.</summary>
    public bool WriteSections { get => _writeSections; set { _writeSections = value; OnPropertyChanged(); } }

    public bool CanWriteSections => _structure;
    /// <summary>Arcade guitar: the guitar part also plays keys (when no keys part) and the other instruments where the guitar is quiet.</summary>
    public bool GuitarFill { get => _guitarFill; set { _guitarFill = value; OnPropertyChanged(); } }
    /// <summary>Slides as HOPO chains (bass and guitar). Off by default: on real charts they cost ≈ 5 % precision.</summary>
    public bool Slides { get => _slides; set { _slides = value; OnPropertyChanged(); } }
    /// <summary>Guitar solos typed by hand («0:25-0:47, 1:24-2:01»); empty = no solos.</summary>
    public string Solos { get => _solos; set { _solos = value ?? ""; OnPropertyChanged(); OnPropertyChanged(nameof(SolosInfo)); } }
    public string SolosInfo
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_solos))
                return L.T("Vacío = sin solos. Escribe los tramos que son solo: 0:25-0:47, 1:24-2:01");
            var bad = new List<string>();
            var spans = StarPowerPlanner.ParseSpans(_solos, bad);
            var txt = spans.Count == 0 ? L.T("Ningún tramo válido")
                : L.X("{0} solo{1}: {2}", spans.Count, spans.Count == 1 ? "" : "s", string.Join(" · ", spans.Select(s => $"{StarPowerPlanner.FormatTime(s.StartMs)}–{StarPowerPlanner.FormatTime(s.EndMs)}")));
            if (bad.Count > 0) txt += L.X(" · no entiendo «{0}» (usa 1:24-2:01)", string.Join("», «", bad));
            return txt;
        }
    }
    /// <summary>The typed solos as spans (empty when the box is empty: no solos).</summary>
    public IReadOnlyList<StarPowerPlanner.Span> ManualSolos => StarPowerPlanner.ParseSpans(_solos);

    private string StemInfo(List<string> stems, string demucs) => !HasAudio ? L.T("Audio: la canción no tiene audio cargado.")
        : stems.Count > 0 ? L.X("Audio: pista propia de la canción ({0}).", string.Join(" + ", stems.Select(Path.GetFileName)))
        : L.X("Audio: {0}", demucs);
    public string DrumsInfo => StemInfo(_drumsStems, L.T("se separa de la mezcla con Demucs (≈ 1 min)."));
    public string BassInfo => StemInfo(_bassStems, L.T("se separa de la mezcla con Demucs."));
    public string GuitarInfo => StemInfo(_guitarStems, L.T("se separa de la mezcla con Demucs (6 pistas; menos limpio que una pista propia)."));
    public string KeysInfo => StemInfo(_keysStems, L.T("se separa de la mezcla con Demucs (pista «piano»; si no hay teclado saldrán notas de otros instrumentos)."));

    // ── tracks that came without Expert ───────────────────────────────

    private InstrumentTrack? TrackOf(InstrumentType t) => _main.InstrumentTracks.FirstOrDefault(x => x.Instrument == t);

    /// <summary>Ticked tracks with notes on lower difficulties only.</summary>
    private List<InstrumentTrack> WithoutExpert =>
        new[] { (_drums, InstrumentType.Drums), (_bass, InstrumentType.Bass), (_guitar, InstrumentType.Guitar), (_keys, InstrumentType.Keys) }
            .Where(p => p.Item1).Select(p => TrackOf(p.Item2)).OfType<InstrumentTrack>().Where(t => ExpertFromLower.GuideOf(t) is not null).ToList();

    public bool HasTracksWithoutExpert => WithoutExpert.Count > 0;

    /// <summary>Only write the difficulties those tracks lack, following the ones they have (<see cref="ExpertFromLower"/>).</summary>
    public bool CompleteExpert { get => _completeExpert; set { _completeExpert = value; ExistingChanged(); } }

    private bool Completes(InstrumentTrack t) => _completeExpert && ExpertFromLower.GuideOf(t) is not null;

    public string CompleteExpertLabel
    {
        get
        {
            var names = WithoutExpert.Select(t => t.Name).ToList();
            var list = names.Count < 2 ? string.Concat(names) : string.Join(", ", names.SkipLast(1)) + L.T(" y ") + names[^1];
            return L.F($"Hacer solo las dificultades que faltan (Expert incluida) en {list}, sin tocar las que ya hay");
        }
    }

    private void ExistingChanged()
    {
        OnPropertyChanged(nameof(CompleteExpert)); OnPropertyChanged(nameof(HasTracksWithoutExpert)); OnPropertyChanged(nameof(CompleteExpertLabel));
        OnPropertyChanged(nameof(ReplaceInfo)); OnPropertyChanged(nameof(HasExistingNotes));
    }

    public string ReplaceInfo
    {
        get
        {
            var parts = new List<string>();
            foreach (var (on, t) in new[] { (_drums, InstrumentType.Drums), (_bass, InstrumentType.Bass), (_guitar, InstrumentType.Guitar), (_keys, InstrumentType.Keys) })
            {
                if (!on) continue;
                var track = TrackOf(t);
                if (track is not null && Completes(track)) continue;      // nothing it has is touched
                int n = track?.NotesByDifficulty.Values.Sum(c => c.Count) ?? 0;
                if (n > 0) parts.Add(L.F($"{track!.Name} ({n} notas en todas las dificultades)"));
            }
            return parts.Count == 0 ? "" : L.X("Al importar se reemplazan las notas que ya tiene {0}. Guarda antes si quieres conservarlas (el .bak también las guarda).", string.Join(L.T(" y "), parts));
        }
    }
    public bool HasExistingNotes => ReplaceInfo.Length > 0;

    public string WorkDirInfo => _workDir is null ? "" : L.X("Archivos generados en: {0}", _workDir);

    // ── environment ───────────────────────────────────────────────────

    public string EnvStatus { get => _envStatus; private set { _envStatus = value; OnPropertyChanged(); } }
    public bool EnvReady { get => _envReady; private set { _envReady = value; OnPropertyChanged(); OnPropertyChanged(nameof(NeedsInstall)); Raise(); MuScriptorChanged(); } }
    public bool NeedsInstall => !EnvReady && !_isInstalling && VocalAiEnvironment.HasTools;
    public string ModelsStatus { get => _modelsStatus; private set { _modelsStatus = value; OnPropertyChanged(); } }
    public bool ModelsReady { get => _modelsReady; private set { _modelsReady = value; OnPropertyChanged(); OnPropertyChanged(nameof(NeedsDownload)); Raise(); } }
    public bool NeedsDownload => EnvReady && !ModelsReady;

    /// <summary>The quick installer finished: look again.</summary>
    public void Recheck() { if (!IsBusy) _ = CheckAsync(); }

    private async Task CheckAsync()
    {
        try { await CheckCoreAsync(); }
        finally
        {
            _checked = true;
            ResumeAutoIfPending();
        }
    }

    /// <summary>Starts the generate + import that was waiting for the environment check, an install or a download.</summary>
    private void ResumeAutoIfPending()
    {
        if (!_autoPending || IsBusy) return;
        _autoPending = false;
        StartAuto();
    }

    private async Task CheckCoreAsync()
    {
        if (!VocalAiEnvironment.HasTools || !ChartAiRunner.HasTools) { EnvStatus = L.T("Faltan los archivos del motor (tools\\vocalai)."); EnvReady = false; return; }
        if (!VocalAiEnvironment.IsInstalled)
        {
            EnvStatus = File.Exists(VocalAiEnvironment.PythonExe)
                ? L.T("El entorno está desactualizado: pulsa «Instalar / actualizar».")
                : L.T("El motor de IA no está instalado todavía (es el mismo que usa «Generar voz»).");
            EnvReady = false;
            return;
        }
        try
        {
            var env = await VocalAiRunner.CheckAsync(CancellationToken.None);
            EnvStatus = env.Summary;
            EnvReady = env.Ok;
            if (!env.Ok) return;
            var models = await ChartAiRunner.CheckAsync(CancellationToken.None);
            ModelsStatus = models.Summary;
            ModelsReady = models.Ready;
            if (IsMuScriptor) await RefreshMuScriptorAsync();
        }
        catch (Exception ex)
        {
            EnvStatus = L.X("No se pudo comprobar el entorno: {0}", ex.Message);
            EnvReady = false;
        }
    }

    // ── generate and import in one go ─────────────────────────────────

    /// <summary>
    /// «Generar e importar»: generates with the options as they are and puts the notes in the chart by
    /// itself; with <paramref name="thenVoice"/> («Generación rápida») it then opens the voice window.
    /// Waits for the environment check, an install or a download when one is still running.
    /// </summary>
    public void StartAuto(bool thenVoice = false)
    {
        if (thenVoice) ThenVoice = true;
        if (IsBusy) { _autoPending = true; return; }   // installing or downloading: start when that is done
        if (CanGenerate)
        {
            AppendLog(ThenVoice ? L.T("Generar e importar, y seguir con la voz.") : L.T("Generar e importar al chart."));
            _ = GenerateAsync(thenImport: true);
            return;
        }
        if (!_checked) { _autoPending = true; StageText = L.T("Generar e importar: comprobando el entorno…"); return; }
        // missing engine or models: the buttons above do it, and this carries on by itself afterwards
        _autoPending = !EnvReady || !ModelsReady;
        StageText = !EnvReady ? L.T("Generar e importar: instala el motor de IA (botón de arriba) y sigo yo en cuanto esté listo.")
            : !ModelsReady ? L.T("Generar e importar: descarga los modelos de STRUM (botón de arriba) y sigo yo en cuanto estén listos.")
            : !HasAudio ? L.T("Generar e importar: la canción no tiene audio.")
            : L.T("Generar e importar: no hay ninguna pista marcada.");
        AppendLog(StageText);
    }

    private async Task InstallEngineAsync()
    {
        _isInstalling = true; IsBusy = true; OnPropertyChanged(nameof(NeedsInstall));
        _cts = new CancellationTokenSource();
        StageText = L.T("Instalando el motor…"); Progress = 0;
        try
        {
            await VocalAiEnvironment.InstallAsync(new Progress<string>(AppendLog), _cts.Token);
            StageText = L.T("Instalación terminada.");
            await CheckAsync();
        }
        catch (OperationCanceledException) { StageText = L.T("Instalación cancelada."); _autoPending = false; }
        catch (Exception ex) { StageText = L.T("Error al instalar."); AppendLog("ERROR: " + ex.Message); AppLog.Error("chartai install", ex); _autoPending = false; }
        finally { _isInstalling = false; IsBusy = false; OnPropertyChanged(nameof(NeedsInstall)); }
        ResumeAutoIfPending();
    }

    private async Task DownloadModelsAsync()
    {
        IsBusy = true;
        _cts = new CancellationTokenSource();
        StageText = L.T("Descargando los modelos de STRUM…"); Progress = 0;
        try
        {
            await ChartAiRunner.InstallAsync(new Progress<VocalAiProgress>(OnProgress), new Progress<string>(AppendLog), _cts.Token);
            StageText = L.T("Modelos descargados.");
            var models = await ChartAiRunner.CheckAsync(CancellationToken.None);
            ModelsStatus = models.Summary;
            ModelsReady = models.Ready;
        }
        catch (OperationCanceledException) { StageText = L.T("Descarga cancelada (se reanuda donde quedó)."); _autoPending = false; }
        catch (Exception ex) { StageText = L.T("Error al descargar."); AppendLog("ERROR: " + ex.Message); AppLog.Error("chartai download", ex); _autoPending = false; }
        finally { IsBusy = false; }
        ResumeAutoIfPending();
    }

    // ── generation ────────────────────────────────────────────────────

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            _isBusy = value;
            OnPropertyChanged(); OnPropertyChanged(nameof(IsEditable));
            foreach (var n in new[] { nameof(DrumsOn), nameof(BassOn), nameof(GuitarOn), nameof(KeysOn) }) OnPropertyChanged(n);
            Raise();
            (RecheckMuScriptorCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }
    public bool IsEditable => !_isBusy;
    public string StageText { get => _stageText; private set { _stageText = value; OnPropertyChanged(); } }
    public double Progress { get => _progress; private set { _progress = value; OnPropertyChanged(); } }
    public string Log => _log.ToString();
    public bool CanGenerate => EnvReady && ModelsReady && HasAudio && _workDir is not null && (_drums || _bass || _guitar || _keys) && !IsBusy;
    public bool HasResult => _result is not null;

    public string ResultSummary
    {
        get
        {
            if (_result is null) return "";
            var parts = new List<string>();
            if (_result.Drums is not null)
                parts.Add(L.X("Batería: {0} golpes en Expert ({1} / {2} / {3} en Hard / Medium / Easy)", _result.Count(InstrumentType.Drums, Difficulty.Expert), _result.Count(InstrumentType.Drums, Difficulty.Hard), _result.Count(InstrumentType.Drums, Difficulty.Medium), _result.Count(InstrumentType.Drums, Difficulty.Easy)));
            foreach (var (t, label) in new[] { (InstrumentType.Bass, L.T("Bajo")), (InstrumentType.Guitar, L.T("Guitarra")), (InstrumentType.Keys, L.T("Teclado")) })
                if (_result.For(t) is not null)
                    parts.Add(L.X("{0}: {1} notas en Expert ({2} / {3} / {4})", label, _result.Count(t, Difficulty.Expert), _result.Count(t, Difficulty.Hard), _result.Count(t, Difficulty.Medium), _result.Count(t, Difficulty.Easy)));
            return string.Join(" · ", parts);
        }
    }

    private readonly Dictionary<string, double> _stageWeights = new()
    {
        ["stems"] = 30, ["stems6"] = 30, ["drums"] = 45, ["bass"] = 25, ["guitar"] = 30, ["keys"] = 20, ["fretformer"] = 40,
        ["muscriptor"] = 60, ["charter"] = 25,
    };
    private readonly Dictionary<string, double> _stageDone = [];

    private void OnProgress(VocalAiProgress p)
    {
        if (p.Stage == "warn") { AppendLog(L.T("AVISO: ") + p.Message); return; }
        if (p.Stage == "install") { Progress = p.Pct; StageText = p.Message; return; }
        var label = p.Stage switch { "stems" or "stems6" => L.T("Pistas"), "drums" => L.T("Batería"), "bass" => L.T("Bajo"), "guitar" => L.T("Guitarra"), "keys" => L.T("Teclado"), "fretformer" => "Fretformer", "muscriptor" => "MuScriptor", "charter" => L.T("Modelo propio"), _ => p.Stage };
        _stageWeights["muscriptor"] = MsSize == "large" ? 250 : 60;      // its share of the wait
        StageText = $"{label}: {p.Message}";
        _stageDone[p.Stage] = p.Pct;
        double total = 0, done = 0;
        foreach (var (stage, w) in _stageWeights)
        {
            if (stage == "drums" && !_drums) continue;
            if (stage == "bass" && !_bass) continue;
            if (stage == "guitar" && !_guitar) continue;
            if (stage == "keys" && !_keys) continue;
            if (stage == "fretformer" && !UsesFretformer3) continue;
            if (stage == "charter" && !UsesCharter) continue;
            if (stage == "muscriptor" && (!_bass || !IsMuScriptor)) continue;
            if (stage == "stems" && (!_drums || _drumsStems.Count > 0) && (!_bass || _bassStems.Count > 0)) continue;
            if (stage == "stems6" && (!_guitar || _guitarStems.Count > 0) && (!_keys || _keysStems.Count > 0)) continue;
            total += w;
            done += w * Math.Clamp(_stageDone.GetValueOrDefault(stage) / 100.0, 0, 1);
        }
        Progress = total > 0 ? 100.0 * done / total : p.Pct;
        AppendLog($"[{label}] {p.Message}");
    }

    private async Task GenerateAsync(bool thenImport = false)
    {
        if (_workDir is null) return;
        _result = null;
        _stageDone.Clear();
        OnPropertyChanged(nameof(HasResult)); OnPropertyChanged(nameof(ResultSummary));
        IsBusy = true;
        _cts = new CancellationTokenSource();
        Progress = 0;
        StageText = L.T("Empezando…");
        try
        {
            var map = _main.GetTempoMap();
            var req = new ChartAiRequest
            {
                WorkDir = _workDir, Drums = _drums, Bass = _bass, Guitar = _guitar, Keys = _keys, GuitarFill = _guitarFill, GuitarEngine = _guitarEngine, DrumEngine = _drumEngine, Slides = _slides,
                BassEngine = _bassEngine,
                DrumsAudio = _drumsStems, BassAudio = _bassStems, GuitarAudio = _guitarStems, KeysAudio = _keysStems, MixAudio = _mix,
                Tempo = map is null ? [] : ChartAiRunner.TempoRows(map),
                Signatures = map is null ? [] : ChartAiRunner.SignatureRows(map),
                VocalSpans = _main.Notes.Where(n => n.DurationMs > 0).Select(n => (n.StartMs, n.EndMs)).ToList(),
                Structure = _structure,
                // a map the user has already corrected in the editor beats anything read from the audio
                SectionsPath = _structure && _main.Sections.Count >= 2
                    ? await ChartAiRunner.WriteSectionsAsync(_workDir, _main.Sections.Select((x, i) => new ChartAiSection
                      {
                          StartBar = i, EndBar = i + 1, StartMs = x.StartMs,
                          EndMs = i + 1 < _main.Sections.Count ? _main.Sections[i + 1].StartMs : x.StartMs + 1,
                          Name = x.Name, Kind = x.Kind, Cls = i,
                      }), _cts.Token)
                    : null,
                TicksPerBeat = _main.TicksPerBeat,
            };
            _result = await ChartAiRunner.RunAsync(req, new Progress<VocalAiProgress>(OnProgress), new Progress<string>(AppendLog), _cts.Token);
            Progress = 100;
            StageText = L.X("Listo: {0}", ResultSummary);
        }
        catch (OperationCanceledException) { StageText = L.T("Cancelado."); AppendLog(L.T("Cancelado.")); _autoPending = false; }
        catch (Exception ex)
        {
            StageText = L.X("Error: {0}", ex.Message);
            AppendLog("ERROR: " + ex.Message);
            AppLog.Error("chartai run", ex);
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(HasResult)); OnPropertyChanged(nameof(ResultSummary));
        }
        if (thenImport && _result is not null) Import();   // «Generar e importar»: no second click
    }

    private void Import()
    {
        if (_result is null) return;
        var grid = _main.BuildTempoGrid();
        int total = 0;
        var keepPhrases = new HashSet<InstrumentType>();
        foreach (var (on, t) in new[] { (_drums, InstrumentType.Drums), (_bass, InstrumentType.Bass), (_guitar, InstrumentType.Guitar), (_keys, InstrumentType.Keys) })
        {
            if (!on || _result.For(t) is null) continue;
            var notes = ChartAiImporter.Build(_result, t, grid);
            if (TrackOf(t) is { } track && Completes(track))
            {
                var guide = ExpertFromLower.GuideOf(track);
                notes = ExpertFromLower.Complete(track, notes[Difficulty.Expert], grid);
                if (track.PhrasesOf(PhraseKind.StarPower).Any()) keepPhrases.Add(t);
                AppendLog(L.F($"{track.Name}: Expert hecha desde el audio siguiendo {guide}; escritas {string.Join(", ", notes.Keys.OrderDescending())}, las demás no se tocan."));
            }
            total += _main.ImportInstrumentNotes(t, notes);
        }
        AppendLog(L.F($"{total} notas importadas."));
        if (_writeSections && _structure && _result.Sections.Count >= 2)
        {
            int n = _main.ApplySections(_result.Sections.Select(x => x.ToSection()).ToList(), L.T("Mapa de la canción"));
            AppendLog(L.X("{0} secciones escritas en el chart: {1}", n, string.Join(", ", _result.Sections.Take(8).Select(x => x.Name))));
        }
        var manual = ManualSolos;
        if (_starPower)
        {
            var done = new List<InstrumentType>();
            foreach (var (on, t) in new[] { (_drums, InstrumentType.Drums), (_bass, InstrumentType.Bass), (_guitar, InstrumentType.Guitar), (_keys, InstrumentType.Keys) })
                if (on && _result.For(t) is not null && !keepPhrases.Contains(t)) done.Add(t);
            if (done.Count > 0) AppendLog(_main.AutoStarPower(vocals: false, instruments: true, only: done, guitarSolos: manual));
        }
        else if (manual.Count > 0 && _guitar && _result.For(InstrumentType.Guitar) is not null)
            AppendLog(L.F($"{_main.SetSolos(InstrumentType.Guitar, manual)} solos de guitarra marcados."));
        Imported?.Invoke();
        if (ThenVoice) ContinueToVocals?.Invoke();
    }

    private void AppendLog(string line)
    {
        _log.AppendLine(line);
        OnPropertyChanged(nameof(Log));
    }

    private void Raise()
    {
        foreach (var c in new[] { InstallCommand, DownloadCommand, GenerateCommand, GenerateImportCommand, CancelCommand, ImportCommand })
            (c as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
