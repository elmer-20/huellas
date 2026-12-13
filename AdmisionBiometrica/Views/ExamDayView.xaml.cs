using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace AdmisionBiometrica.Views;

public partial class ExamDayView : UserControl
{
    private readonly ScannerService _scanner;
    private readonly BackendService _backend;
    private Services.ExamTransferPackage? Offline => App.OfflineExamPackage;
    private byte[]? _capture;
    private string? _controlId, _previewId;
    private JsonElement _references;
    private volatile bool _busy, _reviewPending;
    private bool _loaded, _settingDni;
    private CancellationTokenSource? _automaticCts, _profileCts;
    private Task? _automaticTask;
    private int _automaticGeneration, _displayGeneration;
    private int _validRows;
    private List<Services.OfflineDistributionWorkbook.Row> _offlineValidDistribution = new();
    private int _manualLookupGeneration;
    private string? _manualConfirmedDni;
    public sealed record ProcessItem(int Id, string Codigo, string Nombre)
    {
        public override string ToString() => Nombre;
    }
    public sealed record Comparison(int Id, string Proceso, string Fecha, string Dedo, string Puntaje, string Resultado);
    public sealed record IncidentItem(string Control, string Dni, string Estado, string Motivo, string Usuario, string Fecha);
    private int ProcessId => (Processes.SelectedItem as ProcessItem)?.Id ?? throw new Exception("Seleccione un proceso activo.");
    private static string S(JsonElement obj, string key) => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : "";
    private static bool B(JsonElement obj, string key) => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
    private string SelectedHand => ((ComboBoxItem)Hand.SelectedItem).Tag.ToString()!;
    private string SelectedFinger => ((ComboBoxItem)Finger.SelectedItem).Tag.ToString()!;

    public ExamDayView(ScannerService scanner, BackendService backend)
    {
        InitializeComponent();
        _scanner = scanner;
        _backend = backend;
        DistributionTab.Visibility = App.UserRol == 1 && !App.OfflineExamMode ? Visibility.Visible : Visibility.Collapsed;
        ResolutionPanel.Visibility = App.UserRol == 1 ? Visibility.Visible : Visibility.Collapsed;
        ExportOfflineResultsButton.Visibility = App.OfflineExamMode ? Visibility.Visible : Visibility.Collapsed;
        Loaded += async (_, _) =>
        {
            if (!_loaded) { _loaded = true; await Run(LoadProcesses); }
            RefreshAutomatic();
        };
        Unloaded += (_, _) => RefreshAutomatic();
        IsVisibleChanged += (_, _) => { if (_loaded) RefreshAutomatic(); };
    }

    private void ExamCardsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.NewSize.Width <= 0) return;

        bool wide = e.NewSize.Width >= 1000;
        bool twoColumns = e.NewSize.Width >= 650;
        ExamCards.ColumnDefinitions[1].Width = twoColumns ? ExamCards.ColumnDefinitions[0].Width : new GridLength(0);
        ExamCards.ColumnDefinitions[2].Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

        Grid.SetRow(ExamPhotoCard, twoColumns ? 0 : 1);
        Grid.SetColumn(ExamPhotoCard, twoColumns ? 1 : 0);
        Grid.SetRow(ExamCandidateCard, wide ? 0 : twoColumns ? 1 : 2);
        Grid.SetColumn(ExamCandidateCard, wide ? 2 : 0);
        Grid.SetColumnSpan(ExamCandidateCard, !wide && twoColumns ? 2 : 1);

        ExamPrintCard.Margin = new Thickness(0, 0, twoColumns ? 16 : 0, 16);
        ExamPhotoCard.Margin = wide ? ExamPrintCard.Margin : new Thickness(twoColumns ? 16 : 0, 0, 0, 16);
    }

    private async Task Run(Func<Task> action, CancellationToken cancellation = default)
    {
        if (_busy) return;
        _busy = true;
        Workspace.IsEnabled = false;
        Status.Foreground = (Brush)FindResource("TextPrimary");
        Status.Text = "Procesando. Espere...";
        try { await action(); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Status.Text = ex.Message;
            Status.Foreground = Brushes.Firebrick;
        }
        finally { Workspace.IsEnabled = true; _busy = false; }
    }

    private async Task LoadProcesses()
    {
        var process = ActiveProcess.Required;
        Processes.ItemsSource = new[] { new ProcessItem(process.Id, process.Code, process.Name) };
        Processes.SelectedIndex = 0;
        if (App.OfflineExamMode)
        {
            await RefreshAttendanceCountsAsync();
            Status.Text = "Modo sin conexión · asistencia local del proceso incluido en el paquete.";
            AutoState.Text = "Lector local listo · coloque la huella del postulante";
            return;
        }
        await _backend.EnsureExamSessionAsync();
        await RefreshAttendanceCountsAsync();
        Status.Text = "Coloque su huella para verificar la asistencia automáticamente.";
    }

    private async void ReloadProcesses(object sender, RoutedEventArgs e) { await Run(LoadProcesses); RefreshAutomatic(); }

    private async Task RefreshAttendanceCountsAsync()
    {
        if (Offline is { } offline)
        {
            DoorAttendanceCount.Text = offline.DoorAttendanceCount.ToString("N0");
            BiometricAttendanceCount.Text = offline.BiometricAttendanceCount.ToString("N0");
            return;
        }
        try
        {
            var counts = await _backend.ExamGetAsync($"{ProcessId}/attendance-counts");
            DoorAttendanceCount.Text = S(counts, "puerta");
            BiometricAttendanceCount.Text = S(counts, "biometrica");
        }
        catch (Exception)
        {
            DoorAttendanceCount.Text = "";
            BiometricAttendanceCount.Text = "";
        }
    }

    private void ProcessChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded) return;
        Reset();
        _previewId = null;
        CommitExcel.IsEnabled = false;
        PreviewRows.ItemsSource = null;
        ImportSummary.Text = "";
        AttendanceRows.ItemsSource = null;
        IncidentRows.ItemsSource = null;
        _reviewPending = false;
        RefreshAutomatic();
    }

    private void Reset()
    {
        _manualLookupGeneration++;
        _manualConfirmedDni = null;
        SaveManualButton.IsEnabled = false;
        _displayGeneration++;
        _profileCts?.Cancel();
        _profileCts?.Dispose();
        _profileCts = null;
        _capture = null; _controlId = null;
        _references = default;
        Captured.Source = Reference.Source = Photo.Source = null;
        Comparisons.ItemsSource = null;
        FullName.Text = "";
        Identity.Text = Modality.Text = Program.Text = Location.Text = Seat.Text = CandidateAlert.Text = "";
        PhotoStatus.Text = "Foto de inscripción";
        ReferenceStatus.Text = "";
        DetectedFinger.Text = "Mano y dedo: se identifican automáticamente";
        bool door = ModeTabs.SelectedIndex == 1;
        FirstPrintTitle.Text = door ? "Huella de inscripción 1" : "Huella ingresada";
        SecondPrintTitle.Text = door ? "Huella de inscripción 2" : "Huella de coincidencia";
        FirstPrintPlaceholder.Text = SecondPrintPlaceholder.Text = door ? "Busque el DNI para ver la huella" : "Esperando lectura biométrica";
        FirstPrintStatus.Text = door ? "Primera huella guardada" : "Captura del lector biométrico";
        ManualFingerPanel.Visibility = Visibility.Collapsed;
        ManualAttendance.IsEnabled = SaveIncident.IsEnabled = false;
        _settingDni = true; ManualDni.Text = ""; _settingDni = false;
        DoorDni.Text = "";
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || !ReferenceEquals(e.OriginalSource, ModeTabs)) return;
        Reset();
        Status.Text = "Seleccione un postulante para este control.";
        _reviewPending = false;
        RefreshAutomatic();
    }

    private void CaptureContextChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || Captured == null || _settingDni) return;
        _capture = null; _controlId = null;
        Captured.Source = Reference.Source = null;
        Comparisons.ItemsSource = null;
        ManualAttendance.IsEnabled = SaveIncident.IsEnabled = false;
        _reviewPending = false;
        Status.Text = "Cambió mano o dedo. Coloque nuevamente la huella; la lectura es automática.";
    }

    private async void RefreshAutomatic()
    {
        int generation = ++_automaticGeneration;
        var previous = _automaticCts;
        previous?.Cancel();
        if (_automaticTask != null)
        {
            try { await _automaticTask; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AutoState.Text = "Lector: " + ex.Message; }
        }
        if (ReferenceEquals(_automaticCts, previous)) _automaticCts = null;
        previous?.Dispose();
        if (generation != _automaticGeneration) return;
        _automaticTask = null;
        _automaticCts = null;
        if (!_loaded || !IsLoaded || !IsVisible || ModeTabs.SelectedIndex != 0 || Processes.SelectedItem is not ProcessItem p ||
            (!App.OfflineExamMode && App.ExamToken.Length == 0))
        {
            AutoState.Text = !App.OfflineExamMode && App.ExamToken.Length == 0 ? "Esperando validación de sesión del servidor" : "Lectura automática pausada";
            return;
        }
        _automaticCts = new CancellationTokenSource();
        var token = _automaticCts.Token;
        AutoState.Text = "Lectura automática activa · coloque la huella";
        _automaticTask = Task.Run(() => _scanner.CaptureContinuously(token,
            () => !_reviewPending || _manualConfirmedDni != null,
            image => Dispatcher.InvokeAsync(async () =>
            {
                if (token.IsCancellationRequested || generation != _automaticGeneration) return;
                try
                {
                    while (_busy || (_reviewPending && _manualConfirmedDni == null)) await Task.Delay(25, token);
                }
                catch (OperationCanceledException) { return; }
                if (token.IsCancellationRequested || generation != _automaticGeneration) return;
                if (_manualConfirmedDni != null)
                {
                    _capture = image;
                    SetImage(Captured, Convert.ToBase64String(image), examCapture: true);
                    FirstPrintTitle.Text = "Huella ingresada";
                    FirstPrintStatus.Text = "Última captura · vuelva a colocar el dedo para reemplazarla";
                    Status.Text = "Captura lista. Compare con la referencia y pulse Guardar cuando esté conforme.";
                    return;
                }
                await Run(async () =>
                {
                    Reset();
                    _capture = image;
                    SetImage(Captured, Convert.ToBase64String(image), examCapture: true);
                    AutoState.Text = "Verificando huella...";
                    try
                    {
                        var result = App.OfflineExamMode
                            ? await ScanOfflineAsync(image, null)
                            : await _backend.ExamScanAsync(p.Id, image, "", "", null, token);
                        token.ThrowIfCancellationRequested();
                        await ShowResult(result, false, true);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch
                    {
                        _reviewPending = false;
                        AutoState.Text = "Verificación fallida · retire y coloque otra vez el dedo para reintentar";
                        throw;
                    }
                }, token);
            }).Task.Unwrap(),
            message => Dispatcher.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || generation != _automaticGeneration) return;
                AutoState.Text = message;
            }), () => !_busy), token);
    }

    private void QueueProfile(JsonElement candidate)
    {
        int display = _displayGeneration;
        int pid = ProcessId;
        string dni = S(candidate, "dni");
        _profileCts?.Cancel();
        _profileCts?.Dispose();
        _profileCts = new CancellationTokenSource();
        var token = _profileCts.Token;
        _ = LoadProfile();
        async Task LoadProfile()
        {
            try
            {
                var profile = await _backend.ExamGetAsync($"{pid}/candidate/{dni}?require_assignment=false", token);
                if (token.IsCancellationRequested || display != _displayGeneration) return;
                var photo = S(profile, "foto_b64");
                // El perfil puede no incluir foto aunque ShowPerson ya la haya
                // cargado desde la API institucional. Solo una foto no vacía
                // puede reemplazar la imagen visible.
                if (photo.Length > 0)
                {
                    SetImage(Photo, photo);
                    PhotoStatus.Text = "Foto de esta inscripción";
                }
                else if (Photo.Source == null)
                    PhotoStatus.Text = "Foto no disponible para esta inscripción.";
                if (S(profile, "programa").Length > 0) Program.Text = "Programa de estudios: " + S(profile, "programa");
                if (S(profile, "modalidad").Length > 0) Modality.Text = S(profile, "modalidad");
                if (S(profile, "asiento").Length > 0) Seat.Text = S(profile, "asiento");
                CandidateAlert.Text = S(profile, "alerta");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && display == _displayGeneration && S(candidate, "foto_b64").Length == 0)
                    PhotoStatus.Text = "No se pudo cargar la foto: " + ex.Message;
            }
        }
    }

    private async Task ShowPerson(JsonElement candidate, bool enrich = true)
    {
        _displayGeneration++;
        int display = _displayGeneration;
        _profileCts?.Cancel();
        _profileCts?.Dispose();
        _profileCts = null;
        FullName.Text = S(candidate, "nombres");
        var dni = S(candidate, "dni");
        Identity.Text = dni;
        Modality.Text = S(candidate, "modalidad") is { Length: > 0 } modality ? modality : "No disponible";
        Program.Text = "Programa de estudios: " + (S(candidate, "programa") is { Length: > 0 } program ? program : "Pendiente de completar");
        Location.Text = $"Pabellón: {S(candidate, "pabellon")}     Aula: {S(candidate, "aula")}";
        Seat.Text = S(candidate, "asiento");
        CandidateAlert.Text = S(candidate, "alerta");
        var photo = S(candidate, "foto_b64");
        // Usar la misma API de fotos que el panel de postulantes, filtrada por proceso.
        if (!App.OfflineExamMode)
        {
            try
            {
                var photoBytes = await _backend.GetFotoAsync(dni, ProcessId);
                if (display != _displayGeneration) return;
                if (photoBytes is { Length: > 0 }) photo = Convert.ToBase64String(photoBytes);
            }
            catch (Exception ex)
            {
                if (photo.Length == 0) PhotoStatus.Text = "No se pudo cargar la foto: " + ex.Message;
            }
        }
        // Completar solo con una foto vinculada a esta inscripción, nunca con la foto global por DNI.
        if (enrich && !App.OfflineExamMode && (photo.Length == 0 || S(candidate, "programa").Length == 0 || S(candidate, "modalidad").Length == 0))
        {
            try
            {
                var profile = await _backend.ExamGetAsync($"{ProcessId}/candidate/{dni}?require_assignment=false");
                if (display != _displayGeneration) return;
                if (S(profile, "foto_b64") is { Length: > 0 } enrichedPhoto) photo = enrichedPhoto;
                CandidateAlert.Text = S(profile, "alerta");
                if (S(profile, "programa").Length > 0) Program.Text = "Programa de estudios: " + S(profile, "programa");
                if (S(profile, "modalidad").Length > 0) Modality.Text = S(profile, "modalidad");
                if (S(profile, "asiento").Length > 0) Seat.Text = S(profile, "asiento");
            }
            catch (Exception ex) { CandidateAlert.Text = ex.Message; }
        }
        if (display != _displayGeneration) return;
        SetImage(Photo, photo);
        PhotoStatus.Text = photo.Length > 0 ? "Foto de esta inscripción" : "Foto no disponible para esta inscripción. Consulte al responsable.";
    }

    private async Task ShowResult(JsonElement result, bool declaredDni, bool automatic = false)
    {
        _controlId = S(result, "control_id");
        if (!App.OfflineExamMode && _capture is { } capture &&
            result.TryGetProperty("asistencia", out var attendance) && attendance.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("candidato", out var candidate) && candidate.ValueKind == JsonValueKind.Object)
        {
            await SaveLocalExamCaptureAsync(attendance, S(candidate, "dni"), S(result, "mano"),
                S(result, "dedo"), "verificada", capture, _controlId);
        }
        if (S(result, "estado") == "verificado") await RefreshAttendanceCountsAsync();
        _settingDni = true;
        foreach (ComboBoxItem item in Hand.Items) if (item.Tag.ToString() == S(result, "mano")) Hand.SelectedItem = item;
        foreach (ComboBoxItem item in Finger.Items) if (item.Tag.ToString() == S(result, "dedo")) Finger.SelectedItem = item;
        _settingDni = false;
        var state = S(result, "estado");
        Status.Text = state == "verificado" ? "" : S(result, "mensaje");
        DetectedFinger.Text = S(result, "huella_coincidente_id").Length > 0
            ? $"Huella identificada: mano {S(result, "mano")} · dedo {S(result, "dedo")}"
            : "Mano y dedo: sin identificar";
        Status.Foreground = Brushes.DarkOrange;
        if (result.TryGetProperty("candidato", out var person) && person.ValueKind == JsonValueKind.Object)
        {
            await ShowPerson(person, !automatic);
            if (automatic && (S(person, "foto_b64").Length == 0 || S(person, "programa").Length == 0 || S(person, "modalidad").Length == 0))
                QueueProfile(person);
        }
        if (result.TryGetProperty("referencias", out var references)) ShowComparisons(result, references);
        else if (!App.OfflineExamMode) ShowEvidence(await _backend.ExamGetAsync($"{ProcessId}/controls/{_controlId}/evidence"));
        SaveIncident.IsEnabled = declaredDni && state != "verificado";
        ManualAttendance.IsEnabled = declaredDni && state == "validacion_manual_pendiente";
        // Solo la atención manual iniciada por el operador pausa las nuevas lecturas.
        _reviewPending = declaredDni && state != "verificado";
        AutoState.Text = _reviewPending ? "Atención manual en curso · lectura pausada mientras confirma"
            : "Retire y vuelva a colocar el dedo: cada contacto realiza una nueva búsqueda";
    }

    private Task<JsonElement> ScanOfflineAsync(byte[] image, string? declaredDni)
    {
        var package = Offline ?? throw new InvalidOperationException("No hay un padrón offline abierto.");
        Services.ExamTransferPackage.Candidate? candidate = null;
        Services.ExamTransferPackage.Print? matchedPrint = null;
        string state = "verificado", message = "Identidad verificada e inscripción confirmada.";
        bool attended = false;
        try
        {
            var match = package.Identify(image, declaredDni);
            candidate = package.Find(match.Dni);
            matchedPrint = match.Print;
            attended = package.SaveAttendance(match.Dni, "biometrica", match.Print, image);
            if (!attended) message = "La asistencia biométrica ya estaba registrada para este postulante.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            if (!string.IsNullOrWhiteSpace(declaredDni))
            {
                try { candidate = package.Find(declaredDni); }
                catch (InvalidOperationException) { }
            }
            state = candidate?.Incidente == true ? "incidente_identidad" : "validacion_manual_pendiente";
            message = ex.Message;
            var saved = package.SaveIncident(declaredDni ?? "", state, message, image,
                hand: SelectedHand, finger: SelectedFinger);
            _controlId = saved.Id.ToString();
        }

        if (matchedPrint is not null && candidate is not null)
        {
            _controlId = Guid.NewGuid().ToString();
        }
        candidate ??= null;
        var candidateData = candidate is null ? null : OfflineCandidateData(candidate);
        var references = matchedPrint is null ? new Dictionary<string, string>()
            : new Dictionary<string, string> { [matchedPrint.Id.ToString()] = package.GetFingerprintImage(matchedPrint) };
        var result = new Dictionary<string, object?>
        {
            ["control_id"] = _controlId ?? "",
            ["estado"] = state,
            ["mensaje"] = message,
            ["mano"] = matchedPrint?.Mano ?? SelectedHand,
            ["dedo"] = matchedPrint?.Dedo ?? SelectedFinger,
            ["huella_coincidente_id"] = matchedPrint?.Id.ToString() ?? "",
            ["score"] = "",
            ["candidato"] = candidateData,
            ["comparaciones"] = Array.Empty<object>(),
            ["referencias"] = references,
            ["asistencia"] = null,
            ["coincidencias_otras_personas"] = Array.Empty<object>(),
        };
        return Task.FromResult(JsonSerializer.SerializeToElement(result));
    }

    private Dictionary<string, object?> OfflineCandidateData(Services.ExamTransferPackage.Candidate candidate)
    {
        var package = Offline!;
        return new Dictionary<string, object?>
        {
            ["dni"] = candidate.Dni,
            ["nombres"] = candidate.Nombres,
            ["proceso"] = candidate.Proceso,
            ["estado_admision"] = "INSCRITO",
            ["programa"] = candidate.Programa,
            ["pabellon"] = candidate.Pabellon,
            ["aula"] = candidate.Aula,
            ["asiento"] = candidate.Asiento,
            ["modalidad"] = candidate.Modalidad,
            ["foto_b64"] = candidate.FotoB64,
            ["alerta"] = candidate.Incidente ? "Este postulante tiene un incidente pendiente." : "",
            ["huellas_inscripcion"] = candidate.Huellas.Where(print => print.ProcesoId == package.Info.ProcesoId)
                .Select(print => new Dictionary<string, object?>
                {
                    ["id"] = print.Id, ["mano"] = print.Mano, ["dedo"] = print.Dedo,
                    ["imagen_b64"] = package.GetFingerprintImage(print),
                }).ToArray(),
            ["asistencias"] = package.GetAttendances().Where(row => row.Dni == candidate.Dni)
                .Select(row => new { canal = row.Canal, fecha = row.Fecha, actor = row.Usuario }).ToArray(),
        };
    }

    private void ShowEvidence(JsonElement evidence)
    {
        _references = evidence.GetProperty("referencias").Clone();
        var result = evidence.GetProperty("resultado");
        SetImage(Captured, S(evidence, "captura_b64"), examCapture: true);
        ShowComparisons(result, _references);
    }

    private void ShowComparisons(JsonElement result, JsonElement references)
    {
        _references = references.Clone();
        var rows = new List<Comparison>();
        int.TryParse(S(result, "huella_coincidente_id"), out int currentId);
        if (currentId > 0)
        {
            rows.Add(new(currentId, "Inscripción actual", "", SelectedFinger, S(result, "score"), "Coincide"));
            SetImage(Reference, S(_references, currentId.ToString()));
            ReferenceStatus.Text = Reference.Source == null ? "Esta referencia conserva la plantilla, pero no tiene imagen original disponible." : "Huella original de inscripción.";
        }
        else { Reference.Source = null; ReferenceStatus.Text = "Seleccione una comparación para consultar su imagen original."; }
        if (result.TryGetProperty("comparaciones", out var comparisons))
            foreach (var row in comparisons.EnumerateArray())
                rows.Add(new(row.GetProperty("huella_id").GetInt32(), S(row, "proceso") is { Length: > 0 } name ? name : "Proceso " + S(row, "proceso_id"), LocalDate(S(row, "fecha")),
                    S(row, "mano") + " / " + S(row, "dedo"), S(row, "score"), B(row, "coincide") ? "Coincide" : "No coincide"));
        if (result.TryGetProperty("coincidencias_otras_personas", out var others))
            foreach (var row in others.EnumerateArray())
                rows.Add(new(row.GetProperty("huella_id").GetInt32(), $"Otro DNI {S(row, "dni")} · proceso {S(row, "proceso_id")}", "", "", S(row, "score"), "Discrepancia de identidad"));
        Comparisons.ItemsSource = rows;
    }

    private void ComparisonSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Comparisons.SelectedItem is Comparison item)
        {
            SetImage(Reference, S(_references, item.Id.ToString()));
            ReferenceStatus.Text = Reference.Source == null ? "Imagen original no disponible; el puntaje corresponde a la plantilla conservada." : "Referencia: " + item.Proceso;
        }
    }

    private async void ManualDniChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingDni || !_loaded) return;
        int generation = ++_manualLookupGeneration;
        _manualConfirmedDni = null;
        SaveManualButton.IsEnabled = false;
        _controlId = null;
        _capture = null;
        Captured.Source = null;
        _reviewPending = !string.IsNullOrWhiteSpace(ManualDni.Text);
        ManualFingerPanel.Visibility = Visibility.Collapsed;
        AutoState.Text = _reviewPending ? "Atención manual en curso · termine o borre el DNI para continuar"
            : "Lectura automática activa · coloque su huella";
        ManualAttendance.IsEnabled = SaveIncident.IsEnabled = false;
        _displayGeneration++;
        _profileCts?.Cancel();
        Photo.Source = Reference.Source = null;
        FullName.Text = "Datos del postulante";
        Identity.Text = Modality.Text = Program.Text = Location.Text = Seat.Text = CandidateAlert.Text = "";
        ReferenceStatus.Text = "";
        string dni = ManualDni.Text.Trim();
        if (dni.Length != 8 || !dni.All(c => c >= '0' && c <= '9'))
        {
            Status.Text = dni.Length == 0 ? "" : "Ingrese los 8 dígitos del DNI.";
            return;
        }
        try
        {
            int pid = ProcessId;
            Status.Text = "Buscando postulante...";
            var person = App.OfflineExamMode
                ? JsonSerializer.SerializeToElement(OfflineCandidateData(Offline!.Find(dni)))
                : await _backend.ExamGetAsync($"{pid}/candidate/{dni}?require_assignment=false&include_fingerprints=true");
            if (generation != _manualLookupGeneration || ModeTabs.SelectedIndex != 0 || ProcessId != pid) return;
            await ShowPerson(person, false);
            SecondPrintTitle.Text = "Huella registrada";
            SecondPrintPlaceholder.Text = "Sin imagen de huella registrada";
            ReferenceStatus.Text = "No hay huellas registradas en este proceso.";
            if (person.TryGetProperty("huellas_inscripcion", out var prints) && prints.ValueKind == JsonValueKind.Array && prints.GetArrayLength() > 0)
            {
                var registered = prints.EnumerateArray().ToArray();
                var print = registered.FirstOrDefault(p => S(p, "mano") == SelectedHand && S(p, "dedo") == SelectedFinger);
                if (print.ValueKind == JsonValueKind.Undefined)
                    print = registered.FirstOrDefault(p => S(p, "mano") == SelectedHand);
                if (print.ValueKind == JsonValueKind.Undefined)
                    print = registered[0];
                _settingDni = true;
                foreach (ComboBoxItem item in Hand.Items)
                    if (item.Tag?.ToString() == S(print, "mano")) Hand.SelectedItem = item;
                foreach (ComboBoxItem item in Finger.Items)
                    if (item.Tag?.ToString() == S(print, "dedo")) Finger.SelectedItem = item;
                _settingDni = false;
                SetImage(Reference, S(print, "imagen_b64"));
                SecondPrintTitle.Text = $"Huella {S(print, "mano")} registrada";
                ReferenceStatus.Text = $"Mano {S(print, "mano")} · dedo {S(print, "dedo")}" + (Reference.Source == null ? " · Sin imagen original" : "");
            }
            ManualFingerPanel.Visibility = Visibility.Visible;
            _manualConfirmedDni = dni;
            SaveManualButton.IsEnabled = S(person, "alerta").Length == 0;
            Status.Foreground = (Brush)FindResource("TextSecondary");
            Status.Text = SaveManualButton.IsEnabled ? "Revise la foto y la huella registrada. Pulse Guardar para registrar la asistencia manual." : S(person, "alerta");
        }
        catch (Exception ex)
        {
            if (generation != _manualLookupGeneration) return;
            Status.Text = ex.Message;
            Status.Foreground = Brushes.Firebrick;
        }
    }

    private async void EvaluateDni(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        _controlId = null;
        ManualAttendance.IsEnabled = SaveIncident.IsEnabled = false;
        if (_capture == null) throw new Exception("Capture la huella antes de ingresar la identificación manual.");
        CheckDni(ManualDni.Text.Trim());
        var result = App.OfflineExamMode
            ? await ScanOfflineAsync(_capture, ManualDni.Text.Trim())
            : await _backend.ExamScanAsync(ProcessId, _capture, SelectedHand, SelectedFinger, ManualDni.Text.Trim());
        await ShowResult(result, true);
    });

    private async Task ConfirmManual(bool incident)
    {
        if (_controlId == null) throw new Exception("Evalúe nuevamente el DNI con la captura actual.");
        string actionDescription = incident ? "Incidente registrado desde atención manual por el operador."
            : "Asistencia confirmada desde atención manual por el operador.";
        string text = incident ? "Se conservará la captura y las comparaciones como evidencia. No se confirmará asistencia."
            : "Se registrará asistencia por validación manual con su usuario.";
        if (MessageBox.Show(text, "Confirmar", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) { Status.Text = "Confirmación cancelada."; return; }
        if (App.OfflineExamMode)
        {
            if (!Guid.TryParse(_controlId, out var offlineId)) throw new InvalidOperationException("Control local inválido.");
            if (incident)
                Offline!.UpdateIncident(offlineId, "incidente_identidad", actionDescription);
            else
            {
                if (_capture is not { } offlineCapture) throw new InvalidOperationException("Falta la captura para la asistencia manual.");
                Offline!.SaveAttendance(ManualDni.Text.Trim(), "biometrica",
                    new Services.ExamTransferPackage.Print(0, ProcessId, SelectedHand, SelectedFinger, ""), offlineCapture,
                    "validacion_manual", actionDescription);
                Offline.UpdateIncident(offlineId, "asistencia_manual", actionDescription);
                await RefreshAttendanceCountsAsync();
            }
            Status.Text = incident ? "Incidente y evidencia guardados localmente." : "Asistencia manual guardada localmente.";
            ManualAttendance.IsEnabled = SaveIncident.IsEnabled = false;
            _reviewPending = false;
            AutoState.Text = "Registro guardado localmente · listo para el siguiente postulante";
            return;
        }

        var result = await _backend.ExamPostAsync($"{ProcessId}/manual", new { control_id = _controlId, motivo = actionDescription, incidente = incident });
        if (!incident && _capture is { } capture &&
            result.TryGetProperty("asistencia", out var attendance) && attendance.ValueKind == JsonValueKind.Object)
        {
            await SaveLocalExamCaptureAsync(attendance, ManualDni.Text.Trim(), SelectedHand,
                SelectedFinger, "validacion_manual", capture, _controlId);
            if (!B(attendance, "ya_registrada")) await RefreshAttendanceCountsAsync();
        }
        Status.Text = S(result, "mensaje");
        ManualAttendance.IsEnabled = SaveIncident.IsEnabled = false;
        _reviewPending = false;
        AutoState.Text = "Registro guardado · retire el dedo; listo para el siguiente postulante";
    }
    private async void SaveManual(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        CheckDni(ManualDni.Text.Trim());
        if (_manualConfirmedDni != ManualDni.Text.Trim()) throw new Exception("Espere a que se carguen los datos del DNI.");
        if (_capture == null) throw new Exception("Coloque el dedo en el lector antes de guardar.");
        if (string.IsNullOrWhiteSpace(App.UserEmail)) throw new InvalidOperationException("Se requiere un operador identificado.");
        if (App.OfflineExamMode)
        {
            Offline!.SaveAttendance(_manualConfirmedDni, "biometrica",
                new Services.ExamTransferPackage.Print(0, ProcessId, SelectedHand, SelectedFinger, ""), _capture,
                "validacion_manual", "Validación manual del operador local.");
            await RefreshAttendanceCountsAsync();
            Reset();
            Status.Text = "Asistencia manual guardada localmente.";
            return;
        }
        var pending = new Services.SqliteService.PendingExamAttendance(Guid.NewGuid().ToString(), App.UserEmail,
            ProcessId, _manualConfirmedDni, DateTimeOffset.UtcNow.ToString("O"), _capture);
        await App.Sqlite.EnqueueExamAttendanceAsync(pending);
        string? pendingMessage = null;
        try
        {
            await new Services.ExamAttendanceSync(_backend, App.Sqlite).SendAsync(pending);
            await RefreshAttendanceCountsAsync();
        }
        catch (HttpRequestException) { pendingMessage = "Asistencia guardada en esta PC y pendiente de sincronizar."; }
        catch (OperationCanceledException) { pendingMessage = "Asistencia guardada en esta PC y pendiente de sincronizar."; }
        catch (Exception ex) { pendingMessage = $"Asistencia pendiente en esta PC. El servidor respondió: {ex.Message}"; }
        Reset();
        _reviewPending = false;
        if (pendingMessage is not null) Status.Text = pendingMessage;
        _ = Dispatcher.InvokeAsync(() => ManualDni.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    });

    private async Task SaveLocalExamCaptureAsync(JsonElement attendance, string dni, string hand,
        string finger, string condition, byte[] capture, string? controlId)
    {
        if (B(attendance, "ya_registrada") && !B(attendance, "captura_actualizada")) return;
        try
        {
            await App.Sqlite.SaveExamCaptureAsync(ProcessId, dni, attendance.GetProperty("id").GetInt32(),
                hand, finger, DateTimeOffset.UtcNow.ToString("O"), condition, capture, controlId);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"La asistencia quedó guardada en el servidor. Falló la copia local: {ex.Message}",
                "Examen", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
    private async void SaveIncidentClick(object sender, RoutedEventArgs e) => await Run(() => ConfirmManual(true));

    private static bool IsDigit(char c) => c >= '0' && c <= '9';
    private static bool IsDni(string dni) => dni.Length == 8 && dni.All(IsDigit);

    private void DoorDniTextInput(object sender, TextCompositionEventArgs e)
        => e.Handled = !e.Text.All(IsDigit);

    private void DoorDniPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text ||
            !text.All(IsDigit) || DoorDni.Text.Length - DoorDni.SelectionLength + text.Length > DoorDni.MaxLength)
            e.CancelCommand();
    }

    private async void DoorDniChanged(object sender, TextChangedEventArgs e)
        => await ProcessDoorDni();

    private async Task ProcessDoorDni()
    {
        if (!_loaded || ModeTabs.SelectedIndex != 1) return;
        string dni = DoorDni.Text;
        if (!IsDni(dni)) return;

        await Run(async () =>
        {
            int processId = ProcessId;
            if (!await FindDoor(processId, dni)) return;
            if (App.OfflineExamMode)
            {
                Offline!.SaveAttendance(dni, "puerta");
                DoorDni.Clear();
                Status.Text = "Asistencia en puerta guardada localmente.";
                await RefreshAttendanceCountsAsync();
                _ = Dispatcher.InvokeAsync(() => DoorDni.Focus(), System.Windows.Threading.DispatcherPriority.Input);
                return;
            }
            await _backend.ExamPostAsync($"{processId}/door", new { dni });
            await RefreshAttendanceCountsAsync();
            DoorDni.Clear();
            _ = Dispatcher.InvokeAsync(() => DoorDni.Focus(), System.Windows.Threading.DispatcherPriority.Input);
        });
    }
    private async void DoorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await ProcessDoorDni(); }
    }
    private static void CheckDni(string dni)
    {
        if (!IsDni(dni)) throw new Exception("Ingrese un DNI de ocho dígitos.");
    }
    private async Task<bool> FindDoor(int processId, string dni)
    {
        Captured.Source = Reference.Source = Photo.Source = null;
        FirstPrintStatus.Text = ReferenceStatus.Text = "Buscando huellas de inscripción...";
        FullName.Text = "Buscando..."; Identity.Text = Modality.Text = Program.Text = Location.Text = Seat.Text = CandidateAlert.Text = "";
        JsonElement person;
        try
        {
            person = App.OfflineExamMode
                ? JsonSerializer.SerializeToElement(OfflineCandidateData(Offline!.Find(dni)))
                : await _backend.ExamGetAsync($"{processId}/candidate/{dni}?include_fingerprints=true");
        }
        catch (Exception ex) when (ex.Message == "El DNI no está inscrito en este proceso.")
        {
            FullName.Text = "";
            FirstPrintStatus.Text = ReferenceStatus.Text = "";
            Status.Text = ex.Message;
            Status.Foreground = Brushes.Firebrick;
            return false;
        }
        await ShowPerson(person, false);
        FirstPrintStatus.Text = ReferenceStatus.Text = "Huella no disponible en esta inscripción";
        if (person.TryGetProperty("huellas_inscripcion", out var prints) && prints.ValueKind == JsonValueKind.Array)
        {
            var registered = prints.EnumerateArray().Take(2).ToArray();
            for (int i = 0; i < registered.Length; i++)
            {
                var print = registered[i];
                var image = i == 0 ? Captured : Reference;
                var label = i == 0 ? FirstPrintStatus : ReferenceStatus;
                SetImage(image, S(print, "imagen_b64"));
                label.Text = $"Mano {S(print, "mano")} · {S(print, "dedo")}" + (image.Source == null ? " · Sin imagen original" : "");
            }
        }
        foreach (var a in person.GetProperty("asistencias").EnumerateArray())
        {
            if (S(a, "canal") != "puerta") continue;
            Status.Text = "Ya tiene asistencia en puerta. " + AttendanceText(a);
            return false;
        }

        string alert = S(person, "alerta");
        if (alert.Length > 0)
        {
            Status.Text = alert;
            return false;
        }

        return true;
    }

    private async void DownloadTemplate(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var dialog = new SaveFileDialog { Filter = "Excel (*.xlsx)|*.xlsx", FileName = "Distribucion-examen.xlsx" };
        if (dialog.ShowDialog() != true) { Status.Text = "Descarga cancelada."; return; }
        var workbook = App.OfflineExamMode ? Services.OfflineDistributionWorkbook.CreateTemplate()
            : await _backend.ExamTemplateAsync();
        await File.WriteAllBytesAsync(dialog.FileName, workbook);
        Status.Text = "Plantilla guardada. Escriba el DNI como texto para conservar sus ocho dígitos.";
    });
    private async void PreviewExcel(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        _previewId = null; CommitExcel.IsEnabled = false;
        if (App.UserRol != 1) throw new Exception("Solo el administrador puede cargar Excel.");
        var pid = ProcessId;
        var dialog = new OpenFileDialog { Filter = "Excel (*.xlsx)|*.xlsx" };
        if (dialog.ShowDialog() != true) { Status.Text = "Carga cancelada."; return; }
        if (App.OfflineExamMode)
        {
            var rows = Services.OfflineDistributionWorkbook.Read(dialog.FileName);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var preview = new List<object>();
            _offlineValidDistribution = new();
            foreach (var row in rows)
            {
                var errors = new List<string>();
                if (!IsDni(row.Dni)) errors.Add("DNI debe tener ocho dígitos.");
                if (!seen.Add(row.Dni)) errors.Add("DNI duplicado en el Excel.");
                if (row.Pabellon.Length == 0) errors.Add("Falta pabellón.");
                if (row.Aula.Length == 0) errors.Add("Falta aula.");
                if (row.Asiento.Length == 0 || row.Asiento.Length > 20 || !row.Asiento.All(char.IsDigit))
                    errors.Add("Asiento debe ser un número de hasta 20 dígitos.");
                string names = "", program = row.Programa;
                try
                {
                    var person = Offline!.Find(row.Dni);
                    names = person.Nombres;
                    if (program.Length == 0) program = person.Programa;
                }
                catch (InvalidOperationException) { errors.Add("DNI no inscrito en el proceso descargado."); }
                if (program.Length == 0) errors.Add("Falta programa de estudios en el padrón.");
                bool valid = errors.Count == 0;
                if (valid) _offlineValidDistribution.Add(row with { Asiento = row.Asiento.PadLeft(2, '0'), Programa = program });
                preview.Add(new { Fila = row.Number, Dni = row.Dni, Nombres = names, Programa = program,
                    Pabellon = row.Pabellon, Aula = row.Aula, Asiento = row.Asiento, Error = valid ? "Válido" : string.Join(" | ", errors) });
            }
            _validRows = _offlineValidDistribution.Count;
            ImportSummary.Text = $"{Path.GetFileName(dialog.FileName)} · {_validRows} válidos · {rows.Count - _validRows} con errores. Se guardará en este equipo.";
            PreviewRows.ItemsSource = preview;
            CommitExcel.IsEnabled = _validRows > 0;
            Status.Text = "Vista previa local lista. Aún no se guardó la distribución.";
            return;
        }
        var result = await _backend.ExamPreviewAsync(pid, dialog.FileName);
        _previewId = S(result, "preview_id");
        _validRows = result.GetProperty("validos").GetInt32();
        ImportSummary.Text = $"{Path.GetFileName(dialog.FileName)} · {_validRows} válidos · {S(result, "errores")} con errores. Las filas con errores no se habilitarán.";
        PreviewRows.ItemsSource = result.GetProperty("filas").EnumerateArray().Select(r => new {
            Fila = S(r, "fila"), Dni = S(r, "dni"), Nombres = S(r, "nombres"), Programa = S(r, "programa"),
            Pabellon = S(r, "pabellon"), Aula = S(r, "aula"), Asiento = S(r, "asiento"),
            Error = B(r, "valido") ? "Válido" : S(r, "error") }).ToList();
        CommitExcel.IsEnabled = _validRows > 0;
        Status.Text = "Revise la vista previa. Todavía no se ha guardado la distribución.";
    });
    private async void CommitDistribution(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (App.OfflineExamMode)
        {
            if (App.UserRol != 1 || _offlineValidDistribution.Count == 0)
                throw new Exception("No hay filas válidas para guardar como administrador local.");
            if (MessageBox.Show($"¿Guardar {_offlineValidDistribution.Count} asignaciones en este equipo? Se actualizarán los datos del paquete local.",
                "Confirmar distribución local", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            { Status.Text = "Importación cancelada."; return; }
            foreach (var row in _offlineValidDistribution)
                Offline!.UpdateAssignment(row.Dni, row.Programa, row.Pabellon, row.Aula, row.Asiento);
            Status.Text = $"{_offlineValidDistribution.Count} asignaciones guardadas localmente.";
            _offlineValidDistribution.Clear();
            _validRows = 0;
            CommitExcel.IsEnabled = false;
            return;
        }
        if (_previewId == null) throw new Exception("Valide el Excel primero.");
        if (MessageBox.Show($"¿Guardar {_validRows} asignaciones en {((ProcessItem)Processes.SelectedItem).Nombre}? Se actualizarán las ubicaciones existentes de esos DNI.",
            "Confirmar distribución", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) { Status.Text = "Importación cancelada."; return; }
        var result = await _backend.ExamPostAsync($"{ProcessId}/distribution/commit", new { preview_id = _previewId });
        Status.Text = $"{S(result, "importados")} asignaciones guardadas. " + S(result, "mensaje");
        _previewId = null; CommitExcel.IsEnabled = false;
    });

    private async void LoadRecords(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (App.OfflineExamMode)
        {
            var package = Offline!;
            AttendanceRows.ItemsSource = package.GetAttendances().Select(a =>
            {
                string name = "";
                string modality = "", seat = "";
                try { var candidate = package.Find(a.Dni); name = candidate.Nombres; modality = candidate.Modalidad; seat = candidate.Asiento; } catch (InvalidOperationException) { }
                return new { Dni = a.Dni, Modalidad = modality, Nombres = name, Asiento = seat, Control = a.Canal,
                    Condicion = a.Condicion,
                    Fecha = LocalDate(a.Fecha.ToString("O")), Usuario = a.Usuario };
            }).ToList();
            IncidentRows.ItemsSource = package.GetIncidents().Select(i => new IncidentItem(
                i.Id.ToString(), i.Dni, i.Estado + (i.Resolucion is null ? "" : " · resuelto: " + i.Resolucion),
                i.ResolucionMotivo ?? i.Motivo, i.Usuario, LocalDate(i.Fecha.ToString("O")))).ToList();
            await RefreshAttendanceCountsAsync();
            Status.Text = "Registros locales consultados. Se incluirán en el ZIP de resultados.";
            return;
        }
        var result = await _backend.ExamGetAsync($"{ProcessId}/records");
        await RefreshAttendanceCountsAsync();
        AttendanceRows.ItemsSource = result.GetProperty("asistencias").EnumerateArray().Select(a => new {
            Dni = S(a, "dni"), Modalidad = S(a, "modalidad"), Nombres = S(a, "nombres"),
            Asiento = S(a, "asiento"), Control = S(a, "canal"), Condicion = S(a, "condicion"),
            Fecha = LocalDate(S(a, "fecha")), Usuario = S(a, "actor") }).ToList();
        IncidentRows.ItemsSource = result.GetProperty("incidentes").EnumerateArray().Select(i => new IncidentItem(
            S(i, "control_id"), S(i, "dni"), S(i, "estado"), S(i, "motivo"), S(i, "actor"), LocalDate(S(i, "fecha")))).ToList();
        Status.Text = "Registros consultados. La asistencia en puerta y la biométrica son independientes.";
    });
    private async void ViewIncident(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (IncidentRows.SelectedItem is not IncidentItem item) throw new Exception("Seleccione un incidente.");
        if (App.OfflineExamMode)
        {
            if (!Guid.TryParse(item.Control, out var id)) throw new InvalidOperationException("Control local inválido.");
            var incident = Offline!.GetIncidents().FirstOrDefault(row => row.Id == id)
                ?? throw new InvalidOperationException("No se encontró la evidencia local.");
            ModeTabs.SelectedIndex = 0;
            _controlId = incident.Id.ToString();
            _capture = Convert.FromBase64String(incident.CapturaB64);
            SetImage(Captured, incident.CapturaB64, examCapture: true);
            Comparisons.ItemsSource = null;
            Reference.Source = null;
            if (!string.IsNullOrWhiteSpace(incident.Dni))
                await ShowPerson(JsonSerializer.SerializeToElement(OfflineCandidateData(Offline.Find(incident.Dni))), false);
            Status.Text = $"Evidencia local {incident.Dni}: {incident.Estado}. {incident.Motivo}";
            ManualAttendance.IsEnabled = SaveIncident.IsEnabled = false;
            return;
        }
        ModeTabs.SelectedIndex = 0;
        var evidence = await _backend.ExamGetAsync($"{ProcessId}/controls/{item.Control}/evidence");
        ShowEvidence(evidence);
        ManualAttendance.IsEnabled = SaveIncident.IsEnabled = false;
        _controlId = null; _capture = null;
        if (evidence.GetProperty("resultado").TryGetProperty("candidato", out var p) && p.ValueKind == JsonValueKind.Object) await ShowPerson(p);
        Status.Text = $"Evidencia de {item.Dni}: {item.Estado}. {item.Motivo}. Consulte las huellas en Asistencia biométrica.";
    });

    private async void ResolveIncident(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (App.UserRol != 1 || IncidentRows.SelectedItem is not IncidentItem item) throw new Exception("Seleccione un incidente como administrador.");
        if (ResolutionReason.Text.Trim().Length < 5) throw new Exception("Escriba el motivo de la resolución.");
        if (MessageBox.Show($"¿Confirmar esta resolución para los incidentes pendientes del DNI {item.Dni} en este proceso? La evidencia se conserva y no se registra asistencia.",
            "Resolver incidente", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) { Status.Text = "Resolución cancelada."; return; }
        if (App.OfflineExamMode)
        {
            if (!Guid.TryParse(item.Control, out var id)) throw new InvalidOperationException("Control local inválido.");
            Offline!.ResolveIncident(id, ((ComboBoxItem)Resolution.SelectedItem).Tag.ToString()!, ResolutionReason.Text.Trim());
            ResolutionReason.Text = "";
            await LoadOfflineRecordsAsync();
            Status.Text = "Resolución guardada localmente; se enviará al importar los resultados.";
            return;
        }
        var result = await _backend.ExamPostAsync($"{ProcessId}/resolve", new { control_id = item.Control,
            decision = ((ComboBoxItem)Resolution.SelectedItem).Tag.ToString(), motivo = ResolutionReason.Text.Trim() });
        Status.Text = S(result, "mensaje");
        ResolutionReason.Text = "";
    });

    private Task LoadOfflineRecordsAsync()
    {
        if (Offline is not { } package) return Task.CompletedTask;
        AttendanceRows.ItemsSource = package.GetAttendances().Select(a => new {
            Dni = a.Dni, Nombres = package.Find(a.Dni).Nombres, Control = a.Canal,
            Condicion = a.Condicion,
            Fecha = LocalDate(a.Fecha.ToString("O")), Usuario = a.Usuario }).ToList();
        IncidentRows.ItemsSource = package.GetIncidents().Select(i => new IncidentItem(
            i.Id.ToString(), i.Dni, i.Estado + (i.Resolucion is null ? "" : " · resuelto: " + i.Resolucion),
            i.ResolucionMotivo ?? i.Motivo, i.Usuario, LocalDate(i.Fecha.ToString("O")))).ToList();
        return Task.CompletedTask;
    }

    private async void ExportOfflineResults(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        var package = Offline ?? throw new InvalidOperationException("No hay un padrón offline abierto.");
        var dialog = new SaveFileDialog { Filter = "Huellas de examen (*.zip)|*.zip",
            FileName = $"huellas-examen-{package.Info.Codigo}-{package.Info.Usuario}.zip" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) { Status.Text = "Exportación cancelada."; return; }
        await Task.Run(() => package.ExportResults(dialog.FileName));
        Status.Text = "Huellas biométricas verificadas del examen exportadas. Entregue el ZIP al administrador para importarlas.";
    });

    private static string LocalDate(string value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss") : value;
    private static string AttendanceText(JsonElement attendance) =>
        $" · {S(attendance, "canal")} · {LocalDate(S(attendance, "fecha"))} · {S(attendance, "actor")}";
    private static void SetImage(Image target, string? value, bool examCapture = false)
    {
        target.Source = null;
        if (string.IsNullOrWhiteSpace(value)) return;
        try
        {
            var image = new BitmapImage();
            image.BeginInit(); image.StreamSource = new MemoryStream(Convert.FromBase64String(value));
            image.CacheOption = BitmapCacheOption.OnLoad; image.EndInit(); image.Freeze();
            target.Source = examCapture ? FingerprintPreview.ForExamCapture(image) : image;
        }
        catch (FormatException) { }
        catch (NotSupportedException) { }
    }
}
