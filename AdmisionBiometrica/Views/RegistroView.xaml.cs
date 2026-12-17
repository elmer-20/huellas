using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using OpenCvSharp;

namespace AdmisionBiometrica.Views;

public partial class RegistroView : UserControl
{
    private readonly ScannerService _scanner;
    private readonly BackendService _backend;

    private byte[]? _huellaBytes;
    private byte[]? _huellaIzqBytes;
    private byte[]? _fotoBytes;
    private readonly int?[] _fotoIds = new int?[3];
    private int _idProcesoSeleccionado;
    private string _etapaSeleccionada = "Inscripción";
    private string _dedoSeleccionado = "índice";
    private string _dniActual = "";
    private (int Proceso, string Dni)? _inscripcionConfirmada;
    private (int Proceso, string Dni, string Texto)? _estadoConsultaInscripcion;
    private bool _verificandoInscripcion;
    private int _consultaDniVersion;

    private bool InscripcionBloqueada =>
        BackendService.EsEtapaInscripcion(_etapaSeleccionada) &&
        _inscripcionConfirmada == (_idProcesoSeleccionado, _dniActual);
    private JsonElement _lastComparaciones;
    private string _lastManoComparacion = "";
    private byte[]? _lastHuellaBytesComparacion;
    private bool _lastMatched;
    private int _lastTotal;
    // Detalle por huella puesta (der / izq) — no se pisan entre sí
    private readonly System.Collections.Generic.Dictionary<string, (JsonElement comps, byte[] huella, bool matched, int total)> _detallePorMano = new();

    // Cámara
    private VideoCapture? _camera;
    private DispatcherTimer? _cameraTimer;
    private bool _cameraRunning;

    public RegistroView(ScannerService scanner, BackendService backend)
    {
        InitializeComponent();
        _scanner = scanner;
        _backend = backend;
        CmbEtapa.SelectionChanged += CmbEtapa_SelectionChanged;
        CmbDedo.SelectionChanged += CmbDedo_SelectionChanged;
        ChkIncluirObservadas.Checked += async (_, _) => await GuardarConfigIncluirObservadasAsync(true);
        ChkIncluirObservadas.Unchecked += async (_, _) => await GuardarConfigIncluirObservadasAsync(false);
        Loaded += RegistroView_Loaded;
        Unloaded += RegistroView_Unloaded;
    }

    private async Task GuardarConfigIncluirObservadasAsync(bool incluir)
    {
        try
        {
            await _backend.UpdateTenantConfigAsync(new Dictionary<string, object> { ["incluir_observadas_en_busqueda"] = incluir });
            LogConsola($"Config tenant incluir_observadas_en_busqueda={incluir}");
        }
        catch (Exception ex) { LogConsola($"No se pudo guardar config incluir: {ex.Message}"); }
    }

    private async Task<bool> VerificarYMostrarObservadaAsync(int? personaId, string contexto)
    {
        if (personaId is null || personaId == 0) return false;
        try
        {
            if (await _backend.PersonaTieneObservadasAsync(personaId.Value))
            {
                MostrarModalObservada(personaId.Value, contexto);
                return true;
            }
        }
        catch { }
        return false;
    }

    private void MostrarModalObservada(int personaId, string contexto)
    {
        var win = new System.Windows.Window
        {
            Title = "Huellas observadas",
            Width = 520, Height = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = System.Windows.Window.GetWindow(this),
            Background = (System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White),
            ResizeMode = ResizeMode.NoResize
        };
        var outer = new System.Windows.Controls.StackPanel { Margin = new Thickness(24) };
        var header = new System.Windows.Controls.StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,0,0,12) };
        var icon = new System.Windows.Controls.Border
        {
            Width = 42, Height = 42, CornerRadius = new CornerRadius(21),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF,0xFB,0xEB)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFE,0xF3,0xC7)),
            BorderThickness = new Thickness(1),
            Child = new System.Windows.Controls.TextBlock { Text = "!", FontWeight = FontWeights.Bold, FontSize = 18, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD9,0x77,0x06)), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        header.Children.Add(icon);
        var tp = new System.Windows.Controls.StackPanel { Margin = new Thickness(12,0,0,0), VerticalAlignment = VerticalAlignment.Center };
        tp.Children.Add(new System.Windows.Controls.TextBlock { Text = "Huellas observadas — requiere revisión", FontWeight = FontWeights.Bold, FontSize = 14, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x92,0x4E,0x0A)) });
        tp.Children.Add(new System.Windows.Controls.TextBlock { Text = $"Persona {personaId} ({contexto})", FontSize = 11, Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0,2,0,0) });
        header.Children.Add(tp);
        outer.Children.Add(header);
        outer.Children.Add(new System.Windows.Controls.Border { Height = 1, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE5,0xE7,0xEB)), Margin = new Thickness(0,0,0,12) });
        outer.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "Sus huellas fueron observadas y deben comunicarse al personal técnico para revisión. No se permitirá el registro hasta que un administrador del tenant las revise en 'Observadas'.",
            FontSize = 13, Foreground = System.Windows.Media.Brushes.Black, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,16)
        });
        var btnPanel = new System.Windows.Controls.StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnOk = new System.Windows.Controls.Button { Content = "Entendido", Padding = new Thickness(18,6,18,6), IsDefault = true };
        try { btnOk.Style = (System.Windows.Style)FindResource("BtnPrimary"); } catch { }
        btnOk.Click += (_,__) => win.Close();
        btnPanel.Children.Add(btnOk);
        outer.Children.Add(btnPanel);
        win.Content = outer;
        win.PreviewKeyDown += (__,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) win.Close(); }; win.ShowDialog();
    }

    private void MostrarModalHuellaObservadaGuardada(string mano, string dedo, string mensaje)
    {
        var win = new System.Windows.Window
        {
            Title = "Huella observada guardada",
            Width = 540, Height = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = System.Windows.Window.GetWindow(this),
            Background = (System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White),
            ResizeMode = ResizeMode.NoResize
        };
        var outer = new System.Windows.Controls.StackPanel { Margin = new Thickness(26) };
        var header = new System.Windows.Controls.StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,0,0,14) };
        var icon = new System.Windows.Controls.Border
        {
            Width = 46, Height = 46, CornerRadius = new CornerRadius(23),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF,0xFB,0xEB)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFD,0xE6,0x8A)),
            BorderThickness = new Thickness(1.2),
            Child = new System.Windows.Controls.TextBlock { Text = "⚠", FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        header.Children.Add(icon);
        var tp = new System.Windows.Controls.StackPanel { Margin = new Thickness(14,0,0,0), VerticalAlignment = VerticalAlignment.Center };
        tp.Children.Add(new System.Windows.Controls.TextBlock { Text = "Huella guardada con observación", FontWeight = FontWeights.Bold, FontSize = 15, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x92,0x4E,0x0A)) });
        tp.Children.Add(new System.Windows.Controls.TextBlock { Text = $"Mano: {mano}  •  Dedo: {dedo}", FontSize = 11, Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0,3,0,0) });
        header.Children.Add(tp);
        outer.Children.Add(header);
        outer.Children.Add(new System.Windows.Controls.Border { Height = 1, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE5,0xE7,0xEB)), Margin = new Thickness(0,0,0,14) });
        outer.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "Tu huella se guardó correctamente pero presenta inconsistencias con tu historial.",
            FontSize = 13, Foreground = System.Windows.Media.Brushes.Black, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,8), FontWeight = FontWeights.SemiBold
        });
        outer.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = string.IsNullOrWhiteSpace(mensaje) ? "Por favor acércate a un administrador para que revise y apruebe tu huella en la sección “Observadas”." : mensaje,
            FontSize = 12, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4B,0x55,0x63)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,10)
        });
        var hint = new System.Windows.Controls.Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF,0xFB,0xEB)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFE,0xF3,0xC7)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12,9,12,9), Margin = new Thickness(0,0,0,16)
        };
        hint.Child = new System.Windows.Controls.TextBlock
        {
            Text = "ℹ️  Un administrador debe ir a 👁 Observadas → Aprobar o Rechazar. Hasta entonces tu registro quedará como observado.",
            FontSize = 11, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x92,0x4E,0x0A)), TextWrapping = TextWrapping.Wrap
        };
        outer.Children.Add(hint);
        var btnPanel = new System.Windows.Controls.StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnOk = new System.Windows.Controls.Button { Content = "Entendido", Padding = new Thickness(22,7,22,7), IsDefault = true };
        try { btnOk.Style = (System.Windows.Style)FindResource("BtnPrimary"); } catch { }
        btnOk.Click += (_,__) => win.Close();
        btnPanel.Children.Add(btnOk);
        outer.Children.Add(btnPanel);
        win.Content = outer;
        win.PreviewKeyDown += (__,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) win.Close(); }; win.ShowDialog();
    }

    private void MostrarModalYaExiste(string mano, string dedo, string mensaje)
    {
        var win = new System.Windows.Window
        {
            Title = "Ya existe registro",
            Width = 540, Height = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = System.Windows.Window.GetWindow(this),
            Background = (System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White),
            ResizeMode = ResizeMode.NoResize
        };
        var outer = new System.Windows.Controls.StackPanel { Margin = new Thickness(26) };
        var header = new System.Windows.Controls.StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,0,0,14) };
        var icon = new System.Windows.Controls.Border
        {
            Width = 46, Height = 46, CornerRadius = new CornerRadius(23),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xDB,0xE4,0xFE)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x93,0xC5,0xFD)),
            BorderThickness = new Thickness(1.2),
            Child = new System.Windows.Controls.TextBlock { Text = "ℹ", FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        header.Children.Add(icon);
        var tp = new System.Windows.Controls.StackPanel { Margin = new Thickness(14,0,0,0), VerticalAlignment = VerticalAlignment.Center };
        tp.Children.Add(new System.Windows.Controls.TextBlock { Text = "Ya existe un registro para este proceso", FontWeight = FontWeights.Bold, FontSize = 15, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E,0x40,0xAF)) });
        tp.Children.Add(new System.Windows.Controls.TextBlock { Text = $"Mano: {mano}  •  Dedo: {dedo}", FontSize = 11, Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0,3,0,0) });
        header.Children.Add(tp);
        outer.Children.Add(header);
        outer.Children.Add(new System.Windows.Controls.Border { Height = 1, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE5,0xE7,0xEB)), Margin = new Thickness(0,0,0,14) });
        outer.Children.Add(new System.Windows.Controls.TextBlock { Text = mensaje, FontSize = 12, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1F,0x29,0x37)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,14) });
        var hint = new System.Windows.Controls.Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF,0xF6,0xFF)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xBF,0xDB,0xFE)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12,9,12,9), Margin = new Thickness(0,0,0,16)
        };
        hint.Child = new System.Windows.Controls.TextBlock { Text = "ℹ️ Revisa abajo en “Información existente” y la foto arriba. Un administrador debe ir a 👁 Observadas o eliminar el registro para reemplazarlo.", FontSize = 11, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E,0x40,0xAF)), TextWrapping = TextWrapping.Wrap };
        outer.Children.Add(hint);
        var btnPanel2 = new System.Windows.Controls.StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnOk2 = new System.Windows.Controls.Button { Content = "Entendido", Padding = new Thickness(22,7,22,7), IsDefault = true };
        try { btnOk2.Style = (System.Windows.Style)FindResource("BtnPrimary"); } catch { }
        btnOk2.Click += (_,__) => win.Close();
        btnPanel2.Children.Add(btnOk2);
        outer.Children.Add(btnPanel2);
        win.Content = outer;
        win.PreviewKeyDown += (__,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) win.Close(); }; win.ShowDialog();
    }

    private void CmbDedo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbDedo.SelectedItem is ComboBoxItem item)
            _dedoSeleccionado = item.Content?.ToString()?.ToLowerInvariant() ?? "índice";
        // Normalizar sin acento para el servidor
        _dedoSeleccionado = _dedoSeleccionado.Replace("í", "i");
    }

    private static int GetIntSafe(JsonElement e, string prop, int def = 0)
    {
        return e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : def;
    }

    private static string GetProcesoDisplay(JsonElement e)
    {
        if (e.TryGetProperty("proceso_nombre", out var n) && !string.IsNullOrWhiteSpace(n.GetString())) return n.GetString()!;
        int id = GetIntSafe(e, "id_proceso");
        if (e.TryGetProperty("proceso_id", out var p2) && p2.ValueKind == JsonValueKind.Number) id = p2.GetInt32();
        return id == 0 ? "—" : $"Proceso {id}";
    }

    private static string FormatFecha(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (DateTime.TryParse(raw, out var dt)) return dt.ToString("dd/MM/yyyy HH:mm");
        int t = raw.IndexOf('T');
        if (t > 0 && raw.Length >= 16) return raw.Substring(0, 10) + " " + raw.Substring(11, 5);
        return raw;
    }

    private async void RegistroView_Loaded(object sender, RoutedEventArgs e)
    {
        await CargarProcesos();
        await CargarCamaras();
        IniciarCamara();
        // Cargar config incluir_observadas del tenant
        try
        {
            var cfgJson = await _backend.GetTenantConfigAsync();
            var cfg = JsonDocument.Parse(cfgJson).RootElement;
            if (cfg.TryGetProperty("incluir_observadas_en_busqueda", out var incEl) && incEl.ValueKind == JsonValueKind.True)
                ChkIncluirObservadas.IsChecked = incEl.GetBoolean();
            else if (cfg.TryGetProperty("incluir_observadas_en_busqueda", out var inc2) && inc2.ValueKind == JsonValueKind.False)
                ChkIncluirObservadas.IsChecked = false;
        }
        catch { }
        _ = Dispatcher.BeginInvoke(new Action(() => TxtDni.Focus()));
        Focus();
    }

    private void RegistroView_Unloaded(object sender, RoutedEventArgs e)
    {
        DetenerCamara();
    }

    // ===== Sección 1: Procesos =====

    private Task CargarProcesos()
    {
        var process = ActiveProcess.Required;
        CmbProceso.Items.Clear();
        CmbProceso.Items.Add(new ComboBoxItemProceso { Value = process.Id, Label = process.Name });
        CmbProceso.SelectedIndex = 0;
        _idProcesoSeleccionado = process.Id;
        ActualizarContexto();
        return Task.CompletedTask;
    }

    // ===== Sección 1: Etapa =====

    private void CmbEtapa_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbEtapa.SelectedItem is ComboBoxItem item)
            _etapaSeleccionada = item.Content?.ToString() ?? "Inscripción";
        ActualizarContexto();
    }

    private void ActualizarContexto()
    {
        var procesoLabel = "";
        if (CmbProceso.SelectedItem is ComboBoxItemProceso p)
            procesoLabel = p.Label;

        var estadoInscripcion = "";
        if (BackendService.EsEtapaInscripcion(_etapaSeleccionada))
        {
            if (_verificandoInscripcion) estadoInscripcion = "  |  Consultando Admisión…";
            else if (!InscripcionBloqueada && _estadoConsultaInscripcion is { } estado &&
                estado.Proceso == _idProcesoSeleccionado && estado.Dni == _dniActual)
                estadoInscripcion = $"  |  {estado.Texto}";
        }
        LblContexto.Text = $"DNI: {_dniActual}  |  Proceso: {procesoLabel}  |  Etapa: {_etapaSeleccionada}{estadoInscripcion}";
        ActualizarAvisoInscrito();
        ActualizarEstadoBotonesPorDni();
    }

    private void ActualizarAvisoInscrito()
    {
        TxtAvisoInscrito.Visibility = InscripcionBloqueada && TxtDni.Text.Trim() == _dniActual
            ? Visibility.Visible : Visibility.Collapsed;
    }
    private void ActualizarEstadoBotonesPorDni()
    {
        bool tieneDni = !string.IsNullOrWhiteSpace(_dniActual) && _dniActual.Length == 8;
        // Cámara libre, capturar sí requiere DNI
        BtnIniciarCamara.IsEnabled = true;
        BtnScanHuella.IsEnabled = tieneDni && !InscripcionBloqueada && !_verificandoInscripcion;
        BtnScanHuellaIzq.IsEnabled = BtnScanHuella.IsEnabled;
        BtnTomarFoto.IsEnabled = BtnScanHuella.IsEnabled && _cameraRunning;
        if (InscripcionBloqueada || _verificandoInscripcion) BtnGuardar.IsEnabled = false;
        if (!tieneDni)
        {
            BtnCompareGlobal.IsEnabled = false;
            BtnCompareGlobalIzq.IsEnabled = false;
        }
    }

    private async Task<bool> PermitirCapturaInscripcionAsync(int? consultaVersion = null)
    {
        if (!BackendService.EsEtapaInscripcion(_etapaSeleccionada)) return true;
        if ((_verificandoInscripcion && consultaVersion is null) || TxtDni.Text.Trim() != _dniActual) return false;
        if (InscripcionBloqueada) return false;
        if (ActiveProcess.Current is not { } proceso || _dniActual.Length != 8) return false;

        var dni = _dniActual;
        var etapa = _etapaSeleccionada;
        bool ContextoVigente() => IsLoaded && ActiveProcess.Current?.Id == proceso.Id &&
            _dniActual == dni && TxtDni.Text.Trim() == dni && _etapaSeleccionada == etapa &&
            (consultaVersion is null || consultaVersion == _consultaDniVersion);
        _verificandoInscripcion = true;
        ActualizarContexto();
        try
        {
            bool inscrito = await _backend.EstaInscritoAsync(proceso.Id, dni);
            if (!ContextoVigente()) return false;
            if (!inscrito)
            {
                _estadoConsultaInscripcion = (proceso.Id, dni, "Inscripción sin confirmar");
                return true;
            }

            _inscripcionConfirmada = (proceso.Id, dni);
            _huellaBytes = null;
            _huellaIzqBytes = null;
            _fotoBytes = null;
            ImgHuella.Source = null;
            ImgHuellaIzq.Source = null;
            SetBorderFingerprint(BorderHuella, null);
            SetBorderFingerprint(BorderHuellaIzq, null);
            LogConsola("Ya estás inscrito. Registro disponible solo para consulta.");
            return false;
        }
        catch (Exception ex)
        {
            if (ContextoVigente())
            {
                _estadoConsultaInscripcion = (proceso.Id, dni, "Error al consultar Admisión");
                var detalle = ex is InvalidOperationException ? ex.Message : "No se pudo verificar la inscripción en Admisión.";
                LogConsola(detalle);
                MostrarNotificacion(detalle, false);
            }
            return false;
        }
        finally
        {
            if (consultaVersion is null || consultaVersion == _consultaDniVersion)
            {
                _verificandoInscripcion = false;
                ActualizarContexto();
                ActualizarEstadoGuardar();
            }
        }
    }

    // ===== Sección 1: Consultar DNI =====

    private async void BtnConsultar_Click(object sender, RoutedEventArgs e)
    {
        await ConsultarDni();
    }

    private async void TxtDni_TextChanged(object sender, TextChangedEventArgs e)
    {
        await ConsultarDni();
    }

    private async Task ConsultarDni()
    {
        var version = ++_consultaDniVersion;
        var dni = TxtDni.Text.Trim();
        bool dniCambio = !string.Equals(_dniActual, dni, StringComparison.Ordinal);
        _verificandoInscripcion = false;
        _dniActual = dni;
        _inscripcionConfirmada = null;
        _estadoConsultaInscripcion = null;
        TxtNombres.Text = "";
        TxtApellidos.Text = "";
        ListaRegistros.Children.Clear();
        PanelExistente.Visibility = Visibility.Collapsed;
        Array.Clear(_fotoIds, 0, _fotoIds.Length);
        ImgThumb1.Source = ImgThumb2.Source = ImgThumb3.Source = null;
        _fotoBytes = null;
        if (dniCambio)
        {
            _huellaBytes = null;
            _huellaIzqBytes = null;
            ImgHuella.Source = null;
            ImgHuellaIzq.Source = null;
            SetBorderFingerprint(BorderHuella, null);
            SetBorderFingerprint(BorderHuellaIzq, null);
        }
        ActualizarContexto();
        ActualizarEstadoGuardar();
        ActualizarVisibilidadEliminar();
        if (dni.Length != 8 || !dni.All(c => c is >= '0' and <= '9'))
            return;

        bool ConsultaVigente() => version == _consultaDniVersion && _dniActual == dni && TxtDni.Text.Trim() == dni;

        try
        {
            await PermitirCapturaInscripcionAsync(version);
            if (!ConsultaVigente()) return;
            try
            {
                var fotos = (await _backend.GetFotosAsync(dni))
                    .Where(foto => foto.IdConvocatoria == _idProcesoSeleccionado).ToList();
                if (!ConsultaVigente()) return;
                if (fotos.Count > 0)
                {
                    // El endpoint JPG por DNI devuelve una imagen procesada; se asocia al primer registro del listado.
                    _fotoIds[0] = fotos[0].Id;
                    var fotoBytesExist = await _backend.GetFotoAsync(dni, _idProcesoSeleccionado);
                    if (!ConsultaVigente()) return;
                    if (fotoBytesExist is { Length: > 0 })
                    {
                        var bmp = new BitmapImage(); bmp.BeginInit(); bmp.StreamSource = new MemoryStream(fotoBytesExist); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.EndInit(); bmp.Freeze();
                        ImgThumb1.Source = bmp;
                        LogConsola($"Foto existente cargada ({fotoBytesExist.Length / 1024:0}KB), ID {fotos[0].Id}");
                    }
                }
                if (ConsultaVigente()) ActualizarVisibilidadEliminar();
            }
            catch (Exception ex)
            {
                if (!ConsultaVigente()) return;
                LogConsola($"No se pudieron cargar las fotos: {ex.Message}");
                MostrarNotificacion(ex.Message, false);
            }
            // 1. Consultar datos del postulante desde la API de Admisión (Laravel)
            try
            {
                var postulanteJson = await _backend.GetPostulantePagoAsync(dni, _idProcesoSeleccionado);
                if (!ConsultaVigente()) return;

                if (!string.IsNullOrWhiteSpace(postulanteJson))
                {
                    var pDoc = JsonDocument.Parse(postulanteJson);
                    var root = pDoc.RootElement;

                    // La API puede devolver el postulante directamente o dentro de "data"
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("status", out var statusProp))
                    {
                        if (statusProp.GetBoolean() && root.TryGetProperty("data", out var dataEl))
                            root = dataEl;
                        else if (!statusProp.GetBoolean())
                            root = default;
                    }

                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("nombres", out var n))
                            TxtNombres.Text = n.GetString() ?? "";
                        if (root.TryGetProperty("primer_apellido", out var pa))
                            TxtApellidos.Text = pa.GetString() ?? "";
                        if (root.TryGetProperty("segundo_apellido", out var sa))
                        {
                            var seg = sa.GetString();
                            if (!string.IsNullOrEmpty(seg))
                                TxtApellidos.Text += " " + seg;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!ConsultaVigente()) return;
                System.Diagnostics.Debug.WriteLine($"GetPostulantePago: {ex.Message}");
            }

            // 2. Consultar registros biométricos locales
            try
            {
                var json = await _backend.GetRegistrosAsync(dni);
                if (!ConsultaVigente()) return;

                if (!string.IsNullOrWhiteSpace(json))
                {
                    var doc = JsonDocument.Parse(json);
                    var data = doc.RootElement.GetProperty("data");

                    if (data.GetArrayLength() == 0)
                    {
                        PanelExistente.Visibility = Visibility.Collapsed;
                        return;
                    }

                    PanelExistente.Visibility = Visibility.Visible;

                    foreach (var reg in data.EnumerateArray())
                    {
                        var id = reg.GetProperty("id").GetInt32();
                        var procNombre = GetProcesoDisplay(reg);
                        var etapa = reg.GetProperty("etapa").GetString();
                        var tieneHuella = reg.GetProperty("tiene_huella").GetBoolean();

                        // Si no se poblaron desde la API de Admisión, intentar desde registros locales
                        if (string.IsNullOrEmpty(TxtNombres.Text) && reg.TryGetProperty("nombres", out var n))
                            TxtNombres.Text = n.GetString() ?? "";
                        if (string.IsNullOrEmpty(TxtApellidos.Text) && reg.TryGetProperty("apellidos", out var a))
                            TxtApellidos.Text = a.GetString() ?? "";

                        var border = new Border
                        {
                            Background = (System.Windows.Media.Brush)FindResource("BgInputBrush"),
                            CornerRadius = new CornerRadius(8),
                            Padding = new Thickness(14, 8, 14, 8),
                            Margin = new Thickness(0, 0, 0, 8)
                        };

                        var sp = new StackPanel { Orientation = Orientation.Horizontal };
                        sp.Children.Add(new TextBlock
                        {
                            Text = $"Proceso: {procNombre}  |  Etapa: {etapa}  |  Huella: {(tieneHuella ? "✓" : "✗")}",
                            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary"),
                            FontSize = 13,
                            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                            VerticalAlignment = VerticalAlignment.Center
                        });

                        border.Child = sp;
                        ListaRegistros.Children.Add(border);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!ConsultaVigente()) return;
                System.Diagnostics.Debug.WriteLine($"GetRegistros: {ex.Message}");
                PanelExistente.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            if (!ConsultaVigente()) return;
            MessageBox.Show($"Error al consultar: {ex.Message}", "Consulta",
                            MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ===== Últimos Atendidos =====

    // ===== Sección 3: Captura biométrica =====

    private void SetBorderFingerprint(Border border, byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0)
        {
            border.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0F,0x17,0x2A));
            return;
        }
        try
        {
            var bmp = CreateBitmapFromBytes(bytes);
            border.Background = new System.Windows.Media.ImageBrush(bmp) { Stretch = System.Windows.Media.Stretch.UniformToFill, AlignmentX = System.Windows.Media.AlignmentX.Center, AlignmentY = System.Windows.Media.AlignmentY.Center };
        }
        catch { }
    }

    private async void BtnScanHuella_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_dniActual) || _dniActual.Length != 8) { MostrarNotificacion("Ingresa DNI (8 dígitos) antes de capturar huella", false); TxtDni.Focus(); return; }
        if (!await PermitirCapturaInscripcionAsync()) return;
        _huellaBytes = await ScanHelper.ScanAsync(_scanner, ImgHuella, BtnScanHuella, this);
        SetBorderFingerprint(BorderHuella, _huellaBytes);
        ActualizarEstadoGuardar();

        // Comparación automática por DNI
        if (_huellaBytes != null && !string.IsNullOrEmpty(_dniActual))
        {
            await CompararPorDniAsync(_huellaBytes, "der");
        }

        // Solo habilitar comparación global (manual)
        BtnCompareGlobal.IsEnabled = _huellaBytes != null;
    }

    private async void BtnScanHuellaIzq_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_dniActual) || _dniActual.Length != 8) { MostrarNotificacion("Ingresa DNI (8 dígitos) antes de capturar huella", false); TxtDni.Focus(); return; }
        if (!await PermitirCapturaInscripcionAsync()) return;
        _huellaIzqBytes = await ScanHelper.ScanAsync(_scanner, ImgHuellaIzq, BtnScanHuellaIzq, this);
        SetBorderFingerprint(BorderHuellaIzq, _huellaIzqBytes);
        ActualizarEstadoGuardar();

        // Comparación automática por DNI
        if (_huellaIzqBytes != null && !string.IsNullOrEmpty(_dniActual))
        {
            await CompararPorDniAsync(_huellaIzqBytes, "izq");
        }

        // Solo habilitar comparación global (manual)
        BtnCompareGlobalIzq.IsEnabled = _huellaIzqBytes != null;
    }

    private async Task CompararPorDniAsync(byte[] huellaBytes, string mano)
    {
        LogConsola($"Comparación automática por DNI ({mano}) misma mano...");
        try
        {
            var result = await _backend.CompareByDniAsync(_dniActual, huellaBytes);
            LogConsola($"Respuesta: {result}");
            var json = JsonDocument.Parse(result).RootElement;
            var matchedRaw = json.TryGetProperty("matched", out var mt0) ? mt0.GetBoolean() : false;
            var totalRaw = json.TryGetProperty("total", out var t0) ? t0.GetInt32() : 0;
            // Filtrar solo misma mano para no contar izq vs der en el resumen
            string manoCanonica = mano == "izq" ? "izquierda" : mano == "der" ? "derecha" : mano;
            var compsForFilter = json.TryGetProperty("comparaciones", out var cf) ? cf : default;
            int total = totalRaw; bool matched = matchedRaw;
            if (compsForFilter.ValueKind == JsonValueKind.Array)
            {
                int cntMano = 0; bool hasMatchMano = false;
                foreach (var ci in compsForFilter.EnumerateArray())
                    if (ci.TryGetProperty("mano", out var mv) && string.Equals(mv.GetString(), manoCanonica, StringComparison.OrdinalIgnoreCase))
                    { cntMano++; if (ci.TryGetProperty("coincide", out var ok) && ok.GetBoolean()) hasMatchMano = true; }
                if (cntMano != totalRaw)
                {
                    LogConsola($"Filtrado por mano {manoCanonica}: {cntMano}/{totalRaw} comparaciones (se omite cruzada izq/der)");
                    total = cntMano;
                    matched = hasMatchMano;
                    if (total == 0)
                    {
                        // No hay de esa mano: forzar mensaje
                        json = JsonDocument.Parse($"{{\"matched\":false,\"total\":0,\"comparaciones\":[],\"message\":\"No hay huellas de mano {manoCanonica} para comparar\"}}").RootElement;
                    }
                }
            }

            string tituloCorto, detalleCorto;

            if (matched)
            {
                var score = json.GetProperty("score").GetDouble();
                var reg = json.GetProperty("registro");
                var procNombre = GetProcesoDisplay(reg);
                var etapa = reg.TryGetProperty("etapa", out var _e) ? _e.GetString() : "";
                tituloCorto = $"✅ Coincidencia (Score: {score})";
                detalleCorto = $"Proceso: {procNombre} | Etapa: {etapa}";
            }
            else
            {
                var msg = json.TryGetProperty("message", out var m) ? m.GetString() : "Sin coincidencia";
                var score = json.TryGetProperty("score", out var s) ? s.GetDouble() : 0;
                tituloCorto = total > 0 ? $"❌ Sin coincidencia (Score: {score})" : $"❌ {msg}";
                detalleCorto = total > 0 ? $"Se comparó contra {total} registro(s)" : "";
            }

            MostrarResultadoComparacion(tituloCorto, detalleCorto, matched, mano);
            // Guardar para reapertura por huella puesta (der / izq por separado)
            _lastComparaciones = json.TryGetProperty("comparaciones", out var _lc) ? _lc.Clone() : default;
            _lastManoComparacion = mano; _lastHuellaBytesComparacion = huellaBytes; _lastMatched = matched; _lastTotal = total;
            _detallePorMano[mano] = (_lastComparaciones, huellaBytes, matched, total);
            BtnVerDetalleComparacion.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
            BtnVerDetalleComparacion.Content = $"Ver detalle ({mano})";

            if (total > 0)
            {
                var comparacionesRaw = json.TryGetProperty("comparaciones", out var comps) ? comps : default;
                string manoCanonica2 = mano == "izq" ? "izquierda" : mano == "der" ? "derecha" : mano;
                var filtradasList = new System.Collections.Generic.List<JsonElement>();
                if (comparacionesRaw.ValueKind == JsonValueKind.Array)
                    foreach (var c in comparacionesRaw.EnumerateArray())
                        if (c.TryGetProperty("mano", out var mv) && string.Equals(mv.GetString(), manoCanonica, StringComparison.OrdinalIgnoreCase))
                            filtradasList.Add(c);
                // Si no hay de misma mano, no abrir ventana (evita comparar izq con der)
                if (filtradasList.Count == 0 && comparacionesRaw.ValueKind == JsonValueKind.Array && comparacionesRaw.GetArrayLength() > 0)
                {
                    LogConsola($"Sin huellas de mano {manoCanonica2} para comparar — se omite comparación cruzada izq/der.");
                    return;
                }
                // Construir JsonElement array filtrado para la ventana (usar raw)
                JsonElement comparaciones = comparacionesRaw;
                if (filtradasList.Count != 0 && filtradasList.Count != comparacionesRaw.GetArrayLength())
                {
                    var tmp = JsonDocument.Parse($"[{string.Join(",", filtradasList.Select(e=>e.GetRawText()))}]").RootElement.Clone();
                    comparaciones = tmp;
                    total = filtradasList.Count;
                }
                int aciertos = 0;
                int errores = 0;
                if (comparaciones.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in comparaciones.EnumerateArray())
                    {
                        if (c.TryGetProperty("coincide", out var ok) && ok.GetBoolean())
                            aciertos++;
                        else
                            errores++;
                    }
                }

                // Solo abrir ventana si hay al menos un error (caso mixto o todo mal)
                // Si todo coincide o no hay registros, solo mostrar resultado en el panel
                if (errores > 0)
                {
                    await MostrarVentanaComparacionDni(mano, matched, total, comparaciones, huellaBytes);
                }
                else
                {
                    LogConsola($"✅ Todas las {aciertos} comparaciones coinciden. No se abre ventana detallada.");
                }
            }
        }
        catch (Exception ex)
        {
            bool offline = ex.Message.Contains("127.0.0.1:8080") || ex.Message.Contains("denegó") || ex.Message.Contains("No se puede establecer");
            if (offline)
            {
                try
                {
                    var probeTpl = Services.LocalMatcherService.Extract(huellaBytes);
                    string manoCan = mano=="izq"||mano=="izquierda"?"izquierda":"derecha";
                    string dedoCan = _dedoSeleccionado.Replace("í","i").ToLowerInvariant();
                    var candidatos = await App.Sqlite.GetHuellasAsync(_dniActual, manoCan, dedoCan);
                    double best=0;
                    foreach (var c in candidatos)
                    {
                        string b64 = c["plantilla_b64"]?.ToString() ?? "";
                        if (string.IsNullOrWhiteSpace(b64)) continue;
                        try { var candTpl = Services.LocalMatcherService.FromBase64(b64); double s = Services.LocalMatcherService.Match(probeTpl, candTpl); if (s>best) best=s; } catch {}
                    }
                    if (best >= 40)
                    {
                        LogConsola($"Modo offline SourceAFIS — coincidencia {best:0.##} para {manoCan} {dedoCan} (igual que backend)");
                        MostrarResultadoComparacion($"Coincidencia offline (Score: {best:0.##})", $"Mano {manoCan} {dedoCan}", true, mano);
                    }
                    else if (candidatos.Count>0)
                    {
                        LogConsola($"Modo offline SourceAFIS — sin coincidencia mejor {best:0.##} contra {candidatos.Count} huellas {manoCan} {dedoCan}");
                        MostrarResultadoComparacion($"Sin coincidencia offline (Score: {best:0.##})", $"Se comparó contra {candidatos.Count} local", false, mano);
                        // Abrir modal igual que online para ver huellas locales
                        try
                        {
                            var compsForWin = new System.Collections.Generic.List<Dictionary<string,object>>();
                            string procNombreOffline = "—";
                            try { procNombreOffline = await App.Sqlite.GetNombreProcesoLocalAsync(_idProcesoSeleccionado); } catch { }
                            foreach (var cc in candidatos)
                            {
                                string b64c = cc["plantilla_b64"]?.ToString() ?? "";
                                string imgPath = cc["imagen_path"]?.ToString() ?? "";
                                double sc = 0; bool coincide=false;
                                if (!string.IsNullOrWhiteSpace(b64c)) { try { var ct = Services.LocalMatcherService.FromBase64(b64c); sc = Services.LocalMatcherService.Match(probeTpl, ct); coincide = sc >= 40; } catch {} }
                                compsForWin.Add(new Dictionary<string,object>{ ["id"]=0, ["mano"]=manoCan, ["dedo"]=dedoCan, ["score"]=sc, ["coincide"]=coincide, ["dni"]=_dniActual, ["id_proceso"]=_idProcesoSeleccionado, ["proceso_nombre"]=procNombreOffline, ["etapa"]=_etapaSeleccionada, ["fecha_registro"]=DateTime.Now.ToString("o"), ["imagen_path"]=imgPath });
                            }
                            var jsonStr = System.Text.Json.JsonSerializer.Serialize(compsForWin);
                            var elem = System.Text.Json.JsonDocument.Parse(jsonStr).RootElement.Clone();
                            _lastComparaciones = elem; _lastManoComparacion = mano; _lastHuellaBytesComparacion = huellaBytes; _lastMatched = best>=40; _lastTotal = candidatos.Count;
                            _detallePorMano[mano] = (elem, huellaBytes, best>=40, candidatos.Count);
                            BtnVerDetalleComparacion.Visibility = System.Windows.Visibility.Visible;
                            BtnVerDetalleComparacion.Content = $"Ver detalle ({mano})";
                            await MostrarVentanaComparacionDni(mano, best>=40, candidatos.Count, elem, huellaBytes);
                        } catch {}
                    }
                    else
                    {
                        LogConsola($"Modo offline — primera huella para {manoCan} {dedoCan}, se guardará pendiente");
                        MostrarResultadoComparacion("Primera captura (offline)", "Se guardará local y se validará al sincronizar", true, mano);
                    }
                } catch (Exception ex2) { LogConsola($"Offline compare error: {ex2.Message}"); MostrarResultadoComparacion("Modo offline — sin comparación", "Se guardará local", false, mano); }
            }
            else { LogConsola($"❌ Error comparación: {ex.Message}"); MostrarResultadoComparacion($"❌ Error: {ex.Message}", "", false, mano); }
        }
    }

    private async Task MostrarVentanaComparacionDni(string mano, bool matched, int total,
        JsonElement comparaciones, byte[] huellaBytes)
    {
        var win = new System.Windows.Window
        {
            Title = $"Comparación por DNI — Huella {mano}",
            Width = 1200,
            Height = 850,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = System.Windows.Window.GetWindow(this),
            Background = (System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White)
        };

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(20), Background = (System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White) };
        var panel = new StackPanel { Background = (System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White) };

        // Header
        panel.Children.Add(new TextBlock
        {
            Text = $"DNI: {_dniActual}  |  {total} registro(s) encontrado(s)",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
            Foreground = System.Windows.Media.Brushes.Black,
            Margin = new Thickness(0, 0, 0, 8)
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Huellas grandes • Datos abajo • Botón para búsqueda global",
            FontSize = 11,
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
            Foreground = System.Windows.Media.Brushes.Gray,
            Margin = new Thickness(0, 0, 0, 12)
        });

        panel.Children.Add(new Border { Height = 1, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE2, 0xE8, 0xF0)), Margin = new Thickness(0, 0, 0, 12) });

        if (total == 0 || comparaciones.ValueKind != JsonValueKind.Array)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "No hay registros biométricos para este DNI",
                FontSize = 12,
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                Foreground = System.Windows.Media.Brushes.Gray
            });
        }
        else
        {
            // Agrupar comparaciones de 2 en 2
            var compsList = comparaciones.EnumerateArray().ToList();
            for (int i = 0; i < compsList.Count; i += 2)
            {
                // Fila horizontal con 2 comparaciones
                var pairPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 0, 0, 8)
                };

                // Primera comparación del par
                pairPanel.Children.Add(await BuildComparisonCardAsync(compsList[i], huellaBytes, _backend));

                // Segunda comparación del par (si existe)
                if (i + 1 < compsList.Count)
                {
                    pairPanel.Children.Add(await BuildComparisonCardAsync(compsList[i + 1], huellaBytes, _backend));
                }
                else
                {
                    // Espaciador para mantener alineación
                    pairPanel.Children.Add(new Border { Width = 1, Opacity = 0 });
                }

                panel.Children.Add(pairPanel);
            }
        }

        scroll.Content = panel;
        win.Content = scroll;
        win.PreviewKeyDown += (__,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) win.Close(); }; win.ShowDialog();
    }

    private async Task<Border> BuildComparisonCardAsync(JsonElement comp, byte[] huellaActual, BackendService backend)
    {
        var compId = comp.GetProperty("id").GetInt32();
        var compDni = comp.TryGetProperty("dni", out var _dni) ? _dni.GetString() ?? _dniActual : _dniActual;
        var compProcNombre = GetProcesoDisplay(comp);
        var compEtapa = comp.TryGetProperty("etapa", out var _e2) ? _e2.GetString() : "";
        var compOrigen = comp.TryGetProperty("origen", out var _o) ? _o.GetString() ?? "" : "";
        var compMano = comp.TryGetProperty("mano", out var _m) ? _m.GetString() ?? "" : "";
        var compDedo = comp.TryGetProperty("dedo", out var _dd) ? _dd.GetString() ?? "" : "";
        var compFecha = FormatFecha(comp.TryGetProperty("fecha_registro", out var _f) ? _f.GetString() ?? "" : "");
        var compScore = comp.GetProperty("score").GetDouble();
        var compCoincide = comp.GetProperty("coincide").GetBoolean();

        var borderColor = compCoincide
            ? System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81)
            : System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44);
        var badgeText = compCoincide ? "✅ COINCIDE" : "❌ NO COINCIDE";
        var badgeColor = compCoincide
            ? System.Windows.Media.Color.FromRgb(0x10, 0xB9, 0x81)
            : System.Windows.Media.Color.FromRgb(0xEF, 0x44, 0x44);

        // === IMÁGENES 3:4 (156×208) — 3 ancho, 4 alto, lleno sin bandas, 4 bordes R12 ===
        var bmpActual = CreateBitmapFromBytes(huellaActual);
        var imgActualBorder = new Border
        {
            Width = 156,
            Height = 208,
            CornerRadius = new CornerRadius(12),
            Background = new System.Windows.Media.ImageBrush(bmpActual) { Stretch = System.Windows.Media.Stretch.UniformToFill },
            Clip = new System.Windows.Media.RectangleGeometry(new System.Windows.Rect(0,0,156,208), 12, 12),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE2, 0xE8, 0xF0)),
            BorderThickness = new Thickness(1),
        };

        var imgAlmacenadaBorder = new Border
        {
            Width = 156,
            Height = 208,
            CornerRadius = new CornerRadius(12),
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF7, 0xFA, 0xFC)),
            Clip = new System.Windows.Media.RectangleGeometry(new System.Windows.Rect(0,0,156,208), 12, 12),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE2, 0xE8, 0xF0)),
            BorderThickness = new Thickness(1),
        };

        byte[]? huellaAlmacenadaBytes = null;
        bool pintada = false;
        if (compId != 0)
        {
            try
            {
                // timeout corto para offline (no esperar 30s)
                using var cts = new System.Threading.CancellationTokenSource(1200);
                var t = backend.GetHuellaImagenAsync(compId);
                var completed = await System.Threading.Tasks.Task.WhenAny(t, System.Threading.Tasks.Task.Delay(1200, cts.Token));
                if (completed == t) huellaAlmacenadaBytes = await t;
                if (huellaAlmacenadaBytes != null && huellaAlmacenadaBytes.Length > 0)
                {
                    var bmpAlm = CreateBitmapFromBytes(huellaAlmacenadaBytes);
                    imgAlmacenadaBorder.Background = new System.Windows.Media.ImageBrush(bmpAlm) { Stretch = System.Windows.Media.Stretch.UniformToFill };
                    pintada = true;
                }
            }
            catch { }
            // Fallback local: png_cache/{id}.png o imagen_path del sync (cifrado en servidor, en claro local)
            if (!pintada)
            {
                string fallback = comp.TryGetProperty("imagen_path", out var ip0) ? ip0.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(fallback))
                    fallback = System.IO.Path.Combine(Services.DesktopStorage.FingerprintCache, $"{compId}.png");
                if (!string.IsNullOrWhiteSpace(fallback) && System.IO.File.Exists(fallback))
                {
                    try { var bytes = await Services.LocalCrypto.ReadDecryptedAsync(fallback); var bmpLocal = CreateBitmapFromBytes(bytes); imgAlmacenadaBorder.Background = new System.Windows.Media.ImageBrush(bmpLocal) { Stretch = System.Windows.Media.Stretch.UniformToFill }; pintada = true; } catch { }
                }
            }
            if (!pintada)
                imgAlmacenadaBorder.Child = new System.Windows.Controls.TextBlock { Text = "Sin imagen", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = System.Windows.Media.Brushes.Gray, FontSize=11 };
        }
        else
        {
            // Intentar cargar PNG cacheado local (offline)
            string localPath = comp.TryGetProperty("imagen_path", out var ip) ? ip.GetString() ?? "" : "";
            if (!string.IsNullOrWhiteSpace(localPath) && System.IO.File.Exists(localPath))
            {
                try { var bytes = await Services.LocalCrypto.ReadDecryptedAsync(localPath); var bmpLocal = CreateBitmapFromBytes(bytes); imgAlmacenadaBorder.Background = new System.Windows.Media.ImageBrush(bmpLocal) { Stretch = System.Windows.Media.Stretch.UniformToFill }; pintada = true; } catch { }
            }
            if (!pintada)
                imgAlmacenadaBorder.Child = new System.Windows.Controls.TextBlock { Text = "Sin imagen local — pulsa Sincronizar con servidor encendido", TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = System.Windows.Media.Brushes.Gray, FontSize=10 };
        }

        // Botones 1:N por huella
        Style? btnStyle = null;
        try { btnStyle = (Style)FindResource("BtnSecondary"); } catch { }
        Style? btnPrimaryStyle = null;
        try { btnPrimaryStyle = (Style)FindResource("BtnPrimary"); } catch { }

        var btnBuscarActual = new Button
        {
            Content = "Buscar global",
            FontSize = 11,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ToolTip = "Buscar a quién pertenece esta huella (capturada) en toda la BD"
        };
        if (btnStyle != null) btnBuscarActual.Style = btnStyle;

        var btnBuscarAlmacenada = new Button
        {
            Content = "Buscar global",
            FontSize = 11,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ToolTip = "Buscar a quién pertenece esta huella (almacenada) en toda la BD",
            IsEnabled = huellaAlmacenadaBytes != null
        };
        if (btnStyle != null) btnBuscarAlmacenada.Style = btnStyle;

        // Handler común para búsqueda global - ahora muestra TODAS las coincidencias
        async Task DoBuscarGlobal(byte[]? bytes, Button btn)
        {
            if (bytes == null || bytes.Length == 0)
            {
                System.Windows.MessageBox.Show("No hay imagen de huella disponible.", "B�squeda global", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var old = btn.Content;
            btn.IsEnabled = false;
            btn.Content = "Buscando...";
            try
            {
                var res = await backend.CompareGlobalAsync(bytes);
                var j = JsonDocument.Parse(res).RootElement;
                var matched = j.GetProperty("matched").GetBoolean();
                if (!matched)
                {
                    var w0 = new System.Windows.Window
                    {
                        Title = "Resultado B�squeda global — Sin coincidencia",
                        Width = 420, Height = 220,
                        WindowStartupLocation = WindowStartupLocation.CenterOwner,
                        Owner = System.Windows.Window.GetWindow(this),
                        Background = (System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White),
                        ResizeMode = ResizeMode.NoResize
                    };
                    var sp0 = new StackPanel { Margin = new Thickness(20) };
                    sp0.Children.Add(new TextBlock { Text = "❌ Sin coincidencia global", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEF,0x44,0x44)), Margin = new Thickness(0,0,0,10) });
                    sp0.Children.Add(new TextBlock { Text = "No se encontró a quién pertenece esta huella en la BD.", FontSize = 13, Foreground = System.Windows.Media.Brushes.Black, TextWrapping = TextWrapping.Wrap });
                    var bok0 = new Button { Content = "Cerrar", Width = 90, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,20,0,0) };
                    if (btnPrimaryStyle != null) bok0.Style = btnPrimaryStyle;
                    bok0.Click += (_,__) => w0.Close();
                    sp0.Children.Add(bok0);
                    w0.Content = sp0; w0.PreviewKeyDown += (__,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) w0.Close(); }; w0.ShowDialog();
                    return;
                }

                // Matched - recolectar todas las coincidencias
                int total = 1; JsonElement coincidencias = default; bool hasList = false;
                if (j.TryGetProperty("total", out var tEl)) total = tEl.GetInt32();
                if (j.TryGetProperty("coincidencias", out var cEl) && cEl.ValueKind == JsonValueKind.Array) { coincidencias = cEl; hasList = coincidencias.GetArrayLength() > 0; }

                double bestScore = j.TryGetProperty("score", out var sEl) ? sEl.GetDouble() : 0;
                LogConsola($"[B�squeda global] ✅ {total} coincidencia(s) - Score máx {bestScore}");

                var w = new System.Windows.Window
                {
                    Title = $"Resultado B�squeda global — {total} coincidencia(s)",
                    Width = 520,
                    Height = hasList && total > 3 ? 520 : 380,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = System.Windows.Window.GetWindow(this),
                    Background = (System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White)
                };
                var outer = new StackPanel { Margin = new Thickness(16) };
                outer.Children.Add(new TextBlock { Text = $"✅ Se encontraron {total} coincidencia(s) — Score máx: {bestScore:0.##}", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10,0xB9,0x81)), Margin = new Thickness(0,0,0,12), TextWrapping = TextWrapping.Wrap });
                outer.Children.Add(new Border { Height = 1, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE2,0xE8,0xF0)), Margin = new Thickness(0,0,0,10) });

                var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 380 };
                var list = new StackPanel();

                if (hasList)
                {
                    int idx = 0;
                    foreach (var it in coincidencias.EnumerateArray())
                    {
                        idx++;
                        var cId = it.TryGetProperty("id", out var _id) ? _id.GetInt32() : 0;
                        var cDni = it.TryGetProperty("dni", out var _d) ? _d.GetString() ?? "—" : "—";
                        var cProc = it.TryGetProperty("proceso_nombre", out var _pn) && !string.IsNullOrWhiteSpace(_pn.GetString()) ? _pn.GetString()! : (it.TryGetProperty("id_proceso", out var _p) && _p.ValueKind == JsonValueKind.Number ? (_p.GetInt32() == 0 ? "—" : $"Proceso {_p.GetInt32()}") : "—");
                        var cEtapa = it.TryGetProperty("etapa", out var _e) ? _e.GetString() ?? "—" : "—";
                        var cOrigen = it.TryGetProperty("origen", out var _o) ? _o.GetString() ?? "" : "";
                        var cMano = it.TryGetProperty("mano", out var _m) ? _m.GetString() ?? "" : "";
                        var cFecha = it.TryGetProperty("fecha_registro", out var _f) ? _f.GetString() ?? "" : "";
                        var cScore = it.TryGetProperty("score", out var _s) ? _s.GetDouble() : 0;
                        var isBest = idx == 1;
                        var bg = isBest ? System.Windows.Media.Color.FromRgb(0xEC,0xFD,0xF5) : System.Windows.Media.Color.FromRgb(0xF8,0xFA,0xFC);
                        var borderCol = isBest ? System.Windows.Media.Color.FromRgb(0x10,0xB9,0x81) : System.Windows.Media.Color.FromRgb(0xE2,0xE8,0xF0);
                        var cardItem = new Border
                        {
                            Background = new System.Windows.Media.SolidColorBrush(bg),
                            BorderBrush = new System.Windows.Media.SolidColorBrush(borderCol),
                            BorderThickness = new Thickness(1.5),
                            CornerRadius = new CornerRadius(6),
                            Padding = new Thickness(10,8,10,8),
                            Margin = new Thickness(0,0,0,8)
                        };
                        var sp = new StackPanel();
                        sp.Children.Add(new TextBlock { Text = $"{idx}. DNI: {cDni}  •  ID: {cId} {(isBest ? "⭐ Mejor" : "")}", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.Black });
                        var origenTxt = (string.IsNullOrEmpty(cOrigen) ? "" : cOrigen) + (string.IsNullOrEmpty(cMano) || cMano == "—" ? "" : $" · {cMano}");
                        sp.Children.Add(new TextBlock { Text = $"Proceso: {cProc}  •  Etapa: {cEtapa}" + (origenTxt.Length > 0 ? $"  •  [{origenTxt}]" : ""), FontSize = 11, Foreground = System.Windows.Media.Brushes.Black, Margin = new Thickness(0,2,0,0) });
                        if (!string.IsNullOrEmpty(cFecha)) sp.Children.Add(new TextBlock { Text = $"Fecha: {cFecha}", FontSize = 11, Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0,1,0,0) });
                        sp.Children.Add(new TextBlock { Text = $"Score: {cScore:0.##}", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10,0xB9,0x81)), Margin = new Thickness(0,2,0,0) });
                        cardItem.Child = sp;
                        list.Children.Add(cardItem);
                    }
                }
                else
                {
                    // Fallback: formato antiguo con un solo registro
                    var reg = j.GetProperty("registro");
                    var dni = reg.TryGetProperty("dni", out var _dd) ? _dd.GetString() ?? "—" : "—";
                    var pr = reg.TryGetProperty("proceso_nombre", out var _pn2) && !string.IsNullOrWhiteSpace(_pn2.GetString()) ? _pn2.GetString()! : (reg.TryGetProperty("id_proceso", out var _pp) && _pp.ValueKind == JsonValueKind.Number ? (_pp.GetInt32() == 0 ? "—" : $"Proceso {_pp.GetInt32()}") : "—");
                    var et = reg.TryGetProperty("etapa", out var _ee) ? _ee.GetString() ?? "—" : "—";
                    var f = reg.TryGetProperty("fecha_registro", out var _ff) ? _ff.GetString() ?? "" : "";
                    list.Children.Add(new Border
                    {
                        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xEC,0xFD,0xF5)),
                        BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10,0xB9,0x81)),
                        BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(6), Padding = new Thickness(10,8,10,8),
                        Child = new StackPanel
                        {
                            Children =
                            {
                                new TextBlock { Text = $"DNI: {dni}", FontSize = 13, FontWeight = FontWeights.Bold },
                                new TextBlock { Text = $"Proceso: {pr}  •  Etapa: {et}", FontSize = 11, Margin = new Thickness(0,4,0,0) },
                                new TextBlock { Text = string.IsNullOrEmpty(f) ? "" : $"Fecha: {f}", FontSize = 11, Foreground = System.Windows.Media.Brushes.Gray },
                                new TextBlock { Text = $"Score: {bestScore:0.##}", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x10,0xB9,0x81)), Margin = new Thickness(0,4,0,0) }
                            }
                        }
                    });
                }

                scroll.Content = list;
                outer.Children.Add(scroll);
                var btnOk = new Button { Content = "Cerrar", Width = 90, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,12,0,0) };
                if (btnPrimaryStyle != null) btnOk.Style = btnPrimaryStyle;
                btnOk.Click += (_,__) => w.Close();
                outer.Children.Add(btnOk);
                w.Content = outer;
                w.PreviewKeyDown += (__,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) w.Close(); }; w.ShowDialog();
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Error en búsqueda global:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                btn.IsEnabled = true;
                btn.Content = old;
            }
        }

        btnBuscarActual.Click += async (_,__) => await DoBuscarGlobal(huellaActual, btnBuscarActual);
        btnBuscarAlmacenada.Click += async (_,__) => await DoBuscarGlobal(huellaAlmacenadaBytes, btnBuscarAlmacenada);

        // Columnas izquierda/derecha (imagen + botón)
        var leftCol = new StackPanel { Width = 200 };
        leftCol.Children.Add(new TextBlock { Text = "Capturada", FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0,0,0,6), Foreground = System.Windows.Media.Brushes.Black });
        leftCol.Children.Add(imgActualBorder);
        leftCol.Children.Add(btnBuscarActual);

        var rightCol = new StackPanel { Width = 200 };
        rightCol.Children.Add(new TextBlock { Text = "Almacenada", FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0,0,0,6), Foreground = System.Windows.Media.Brushes.Black });
        rightCol.Children.Add(imgAlmacenadaBorder);
        rightCol.Children.Add(btnBuscarAlmacenada);

        // Grid superior: dos huellas lado a lado
        var topGrid = new Grid();
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(leftCol, 0); topGrid.Children.Add(leftCol);
        Grid.SetColumn(rightCol, 2); topGrid.Children.Add(rightCol);

        // Datos abajo (detallado)
        var datosPanel = new StackPanel { Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
        var dniRow = new TextBlock { Text = $"DNI: {compDni}", FontSize = 13, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E,0x3A,0x8A)), TextWrapping = TextWrapping.Wrap };
        datosPanel.Children.Add(dniRow);
        var procRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0,4,0,0) };
        procRow.Children.Add(new Border { Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE0,0xE7,0xFF)), CornerRadius = new CornerRadius(4), Padding = new Thickness(6,2,6,2), Margin = new Thickness(0,0,6,0), Child = new TextBlock { Text = compProcNombre, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E,0x3A,0x8A)) } });
        procRow.Children.Add(new Border { Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFE,0xF3,0xC7)), CornerRadius = new CornerRadius(4), Padding = new Thickness(6,2,6,2), Child = new TextBlock { Text = compEtapa ?? "", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x92,0x4E,0x0A)) } });
        string manoDedoTxt = compMano;
        if (!string.IsNullOrWhiteSpace(compDedo)) manoDedoTxt += $" • {compDedo}";
        var origenTxt = (string.IsNullOrEmpty(compOrigen) ? "" : compOrigen) + (string.IsNullOrEmpty(manoDedoTxt) || manoDedoTxt == "—" ? "" : $" · {manoDedoTxt}");
        if (origenTxt.Length > 0)
            procRow.Children.Add(new Border { Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF1,0xF5,0xF9)), CornerRadius = new CornerRadius(4), Padding = new Thickness(6,2,6,2), Child = new TextBlock { Text = origenTxt, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = System.Windows.Media.Brushes.Gray } });
        datosPanel.Children.Add(procRow);
        if (!string.IsNullOrWhiteSpace(compDedo))
            datosPanel.Children.Add(new TextBlock { Text = $"Dedo: {compDedo}  •  Mano: {compMano}", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Foreground = System.Windows.Media.Brushes.Black, Margin = new Thickness(0,4,0,0) });
        datosPanel.Children.Add(new TextBlock { Text = $"ID: {compId}  •  Fecha: {(string.IsNullOrEmpty(compFecha) ? "—" : compFecha)}", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0,4,0,0), TextWrapping = TextWrapping.Wrap });

        // Resultado abajo (score + badge)
        var resultadoPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
        resultadoPanel.Children.Add(new TextBlock { Text = $"Score: {compScore:0.##}", FontSize = 13, FontWeight = FontWeights.Bold, Foreground = new System.Windows.Media.SolidColorBrush(badgeColor), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,8,0) });
        resultadoPanel.Children.Add(new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(badgeColor),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 3, 8, 3),
            Child = new TextBlock { Text = badgeText, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = System.Windows.Media.Brushes.White }
        });

        var root = new StackPanel();
        root.Children.Add(topGrid);
        root.Children.Add(datosPanel);
        root.Children.Add(resultadoPanel);

        var card = new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF7, 0xFA, 0xFC)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(borderColor),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 10, 0),
            Width = 440,
            Child = root
        };
        return card;
    }

    private static BitmapSource CreateBitmapFromBytes(byte[] bytes)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.StreamSource = new MemoryStream(bytes);
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private async void BtnCompareGlobalIzq_Click(object sender, RoutedEventArgs e)
    {
        if (_huellaIzqBytes == null) return;

        BtnCompareGlobalIzq.IsEnabled = false;

        try
        {
            bool incluir = ChkIncluirObservadas.IsChecked == true;
            var result = await _backend.CompareGlobalAsync(_huellaIzqBytes, mano: "izquierda", incluirObservadas: incluir);
            var json = JsonDocument.Parse(result).RootElement;
            var matched = json.GetProperty("matched").GetBoolean();

            string titulo, detalle;

            if (matched)
            {
                var score = json.GetProperty("score").GetDouble();
                var reg = json.GetProperty("registro");
                var dni = reg.TryGetProperty("dni", out var _d) ? _d.GetString() : "—";
                var procNombre = GetProcesoDisplay(reg);
                var etapa = reg.TryGetProperty("etapa", out var _e) ? _e.GetString() : "";

                titulo = $"✅ Match global (Score: {score})";
                detalle = $"DNI: {dni} | Proceso: {procNombre} | Etapa: {etapa}";
            }
            else
            {
                titulo = "❌ No se encontró coincidencia en toda la base de datos";
                detalle = "";
            }

            MostrarResultadoComparacion(titulo, detalle, matched, "izq");
            if (matched)
            {
                try
                {
                    var reg2 = JsonDocument.Parse(result).RootElement.GetProperty("registro");
                    int pid = GetIntSafe(reg2, "persona_id");
                    var dni2 = reg2.TryGetProperty("dni", out var _dd) ? _dd.GetString() : "";
                    await VerificarYMostrarObservadaAsync(pid, $"global izq {dni2}");
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            bool offline = ex.Message.Contains("127.0.0.1:8080") || ex.Message.Contains("denegó") || ex.Message.Contains("No se puede establecer");
            if (offline && _huellaIzqBytes != null)
            {
                try
                {
                    var probe = Services.LocalMatcherService.Extract(_huellaIzqBytes);
                    var all = await App.Sqlite.GetAllHuellasAsync();
                    double best=0; string bestDni="—"; int bestProc=0; string bestEtapa="";
                    foreach (var h in all)
                    {
                        string b64 = h["plantilla_b64"]?.ToString() ?? "";
                        if (string.IsNullOrWhiteSpace(b64)) continue;
                        try { var cand = Services.LocalMatcherService.FromBase64(b64); double sc = Services.LocalMatcherService.Match(probe, cand); if (sc > best) { best=sc; bestDni=h["documento"]?.ToString()??"—"; bestProc=Convert.ToInt32(h["proceso_id"]??0); bestEtapa=h["etapa"]?.ToString()??""; } } catch {}
                    }
                    bool matchedLocal = best >= 40;
                    string bestProcNombre = bestProc == 0 ? "—" : await App.Sqlite.GetNombreProcesoLocalAsync(bestProc);
                    string titulo2 = matchedLocal ? $"✅ Match global offline (Score: {best:0.##})" : "❌ Sin coincidencia offline";
                    string detalle2 = matchedLocal ? $"DNI: {bestDni} | Proceso: {bestProcNombre} | Etapa: {bestEtapa}" : $"Se comparó contra {all.Count} local";
                    MostrarResultadoComparacion(titulo2, detalle2, matchedLocal, "izq");
                } catch (Exception ex2) { MostrarResultadoComparacion($"❌ Error offline: {ex2.Message}", "", false, "izq"); }
            }
            else MostrarResultadoComparacion($"❌ Error: {ex.Message}", "", false, "izq");
        }
        finally
        {
            BtnCompareGlobalIzq.IsEnabled = true;
        }
    }

    private async void BtnCompareGlobal_Click(object sender, RoutedEventArgs e)
    {
        if (_huellaBytes == null) return;

        BtnCompareGlobal.IsEnabled = false;

        try
        {
            bool incluir = ChkIncluirObservadas.IsChecked == true;
            var result = await _backend.CompareGlobalAsync(_huellaBytes, mano: "derecha", incluirObservadas: incluir);
            var json = JsonDocument.Parse(result).RootElement;
            var matched = json.GetProperty("matched").GetBoolean();

            string titulo, detalle;

            if (matched)
            {
                var score = json.GetProperty("score").GetDouble();
                var reg = json.GetProperty("registro");
                var dni = reg.TryGetProperty("dni", out var _d) ? _d.GetString() : "—";
                var procNombre = GetProcesoDisplay(reg);
                var etapa = reg.TryGetProperty("etapa", out var _e) ? _e.GetString() : "";

                titulo = $"✅ Match global (Score: {score})";
                detalle = $"DNI: {dni} | Proceso: {procNombre} | Etapa: {etapa}";
            }
            else
            {
                titulo = "❌ No se encontró coincidencia en toda la base de datos";
                detalle = "";
            }

            MostrarResultadoComparacion(titulo, detalle, matched, "der");
            if (matched)
            {
                try
                {
                    var reg2 = JsonDocument.Parse(result).RootElement.GetProperty("registro");
                    int pid = GetIntSafe(reg2, "persona_id");
                    var dni2 = reg2.TryGetProperty("dni", out var _dd2) ? _dd2.GetString() : "";
                    await VerificarYMostrarObservadaAsync(pid, $"global der {dni2}");
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            bool offline = ex.Message.Contains("127.0.0.1:8080") || ex.Message.Contains("denegó") || ex.Message.Contains("No se puede establecer");
            if (offline && _huellaBytes != null)
            {
                try
                {
                    var probe = Services.LocalMatcherService.Extract(_huellaBytes);
                    var all = await App.Sqlite.GetAllHuellasAsync();
                    double best=0; string bestDni="—"; int bestProc=0; string bestEtapa="";
                    foreach (var h in all)
                    {
                        string b64 = h["plantilla_b64"]?.ToString() ?? "";
                        if (string.IsNullOrWhiteSpace(b64)) continue;
                        try { var cand = Services.LocalMatcherService.FromBase64(b64); double sc = Services.LocalMatcherService.Match(probe, cand); if (sc > best) { best=sc; bestDni=h["documento"]?.ToString()??"—"; bestProc=Convert.ToInt32(h["proceso_id"]??0); bestEtapa=h["etapa"]?.ToString()??""; } } catch {}
                    }
                    bool matchedLocal = best >= 40;
                    string bestProcNombre = bestProc == 0 ? "—" : await App.Sqlite.GetNombreProcesoLocalAsync(bestProc);
                    string titulo2 = matchedLocal ? $"✅ Match global offline (Score: {best:0.##})" : "❌ Sin coincidencia offline";
                    string detalle2 = matchedLocal ? $"DNI: {bestDni} | Proceso: {bestProcNombre} | Etapa: {bestEtapa}" : $"Se comparó contra {all.Count} local";
                    MostrarResultadoComparacion(titulo2, detalle2, matchedLocal, "der");
                } catch (Exception ex2) { MostrarResultadoComparacion($"❌ Error offline: {ex2.Message}", "", false, "der"); }
            }
            else MostrarResultadoComparacion($"❌ Error: {ex.Message}", "", false, "der");
        }
        finally
        {
            BtnCompareGlobal.IsEnabled = true;
        }
    }

    private void MostrarResultadoComparacion(string titulo, string detalle, bool matched, string mano)
    {
        PanelResultadoBio.Visibility = Visibility.Visible;
        EmptyResultado.Visibility = Visibility.Collapsed;
        TxtResultadoBio.Text = titulo;
        TxtResultadoBio.Foreground = matched
            ? (System.Windows.Media.Brush)FindResource("Success")
            : (System.Windows.Media.Brush)FindResource("Danger");
        TxtResultadoBioDetail.Text = detalle;
        LogConsola($"Comparación ({mano}): {titulo} {detalle}");
    }
    private async void BtnVerDetalleComparacion_Click(object sender, RoutedEventArgs e)
    {
        // Por cada huella puesta: si hay der e izq, deja elegir cuál reabrir
        if (_detallePorMano.Count == 0)
        {
            if (_lastComparaciones.ValueKind != JsonValueKind.Array || _lastHuellaBytesComparacion == null) return;
            await MostrarVentanaComparacionDni(_lastManoComparacion, _lastMatched, _lastTotal, _lastComparaciones, _lastHuellaBytesComparacion);
            return;
        }
        if (_detallePorMano.Count == 1)
        {
            var kv = System.Linq.Enumerable.First(_detallePorMano);
            await MostrarVentanaComparacionDni(kv.Key, kv.Value.matched, kv.Value.total, kv.Value.comps, kv.Value.huella);
            return;
        }
        var win = new System.Windows.Window { Title = "Ver detalle por huella", Width = 360, Height = 180, WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = System.Windows.Window.GetWindow(this) };
        var sp = new StackPanel { Margin = new Thickness(20) };
        sp.Children.Add(new TextBlock { Text = "Elige qué huella comparar:", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,12) });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var kv in _detallePorMano)
        {
            var b = new Button { Content = $"Ver {kv.Key} ({kv.Value.total})", Padding = new Thickness(12,6,12,6), Margin = new Thickness(0,0,8,0) };
            string key = kv.Key;
            b.Click += async (_,__) => { win.Close(); var v = _detallePorMano[key]; await MostrarVentanaComparacionDni(key, v.matched, v.total, v.comps, v.huella); };
            row.Children.Add(b);
        }
        sp.Children.Add(row);
        win.Content = sp;
        win.PreviewKeyDown += (_,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) win.Close(); };
        win.ShowDialog();
    }

    private void BtnMostrarIzq_Click(object sender, RoutedEventArgs e)
    {
        ImgHuellaPreview.Source = ImgHuellaIzq.Source;
    }

    private void BtnMostrarDer_Click(object sender, RoutedEventArgs e)
    {
        ImgHuellaPreview.Source = ImgHuella.Source;
    }

    // ===== Sección 4: Cámara =====

    private static readonly VideoCaptureAPIs[] CameraBackends =
    {
        VideoCaptureAPIs.MSMF,
        VideoCaptureAPIs.DSHOW,
        VideoCaptureAPIs.ANY
    };
    private VideoCaptureAPIs _cameraBackend = VideoCaptureAPIs.MSMF;

    private async Task CargarCamaras()
    {
        CmbCamara.Items.Clear();

        var camaras = new List<(int Index, string Name)>();

        try
        {
            await Task.Run(() =>
            {
                // Mantener el mismo backend para los indices de la lista.
                foreach (var backend in CameraBackends)
                {
                    for (int i = 0; i < 5; i++)
                    {
                        try
                        {
                            using var cap = new VideoCapture(i, backend);
                            if (cap.IsOpened())
                                camaras.Add((i, $"Cámara {i}"));
                        }
                        catch { }
                    }
                    if (camaras.Count > 0)
                    {
                        _cameraBackend = backend;
                        break;
                    }
                }
            });
        }
        catch { }

        if (camaras.Count == 0)
            camaras.Add((0, "Cámara predeterminada"));

        foreach (var (index, name) in camaras)
            CmbCamara.Items.Add(new ComboBoxItemCamara { Index = index, Name = name });

        CmbCamara.SelectedIndex = 0;
        CmbCamara.DisplayMemberPath = "Name";
    }

    private void CmbCamara_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_cameraRunning) DetenerCamara();
    }

    private void BtnIniciarCamara_Click(object sender, RoutedEventArgs e)
    {
        IniciarCamara();
    }

    private void IniciarCamara()
    {
        var index = 0;
        if (CmbCamara.SelectedItem is ComboBoxItemCamara cam)
            index = cam.Index;

        // Liberar cámara anterior si existe
        _camera?.Dispose();
        _camera = null;

        // Usar primero el backend que detecto la camara seleccionada.
        foreach (var backend in new[] { _cameraBackend }.Concat(CameraBackends).Distinct())
        {
            try
            {
                _camera = new VideoCapture(index, backend);
                if (_camera.IsOpened())
                    break;
            }
            catch (Exception ex)
            {
                LogConsola($"Error al abrir cámara {index} con {backend}: {ex.Message}");
            }
            _camera?.Dispose();
            _camera = null;
        }

        if (_camera == null || !_camera.IsOpened())
        {
            MessageBox.Show($"No se pudo abrir la cámara (índice {index}).",
                            "Cámara", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Usar resolución nativa de la cámara (forzar 1080p rompe integradas 640×480)
        try
        {
            var w = _camera.Get(VideoCaptureProperties.FrameWidth);
            var h = _camera.Get(VideoCaptureProperties.FrameHeight);
            LogConsola($"Cámara {index} resolución nativa: {(int)w}×{(int)h} — para Full HD usa una USB 1080p");
        }
        catch (Exception ex)
        {
            LogConsola($"No se pudo leer resolución: {ex.Message}");
        }

        _cameraRunning = true;
        _cameraTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _cameraTimer.Tick += CamaraTick;
        _cameraTimer.Start();

        BtnIniciarCamara.IsEnabled = false;
        BtnDetenerCamara.IsEnabled = true;
        ActualizarEstadoBotonesPorDni();
    }

    private void CamaraTick(object? sender, EventArgs e)
    {
        try
        {
            if (!_cameraRunning || _camera == null) return;

            using var frame = new Mat();
            _camera.Read(frame);

            if (frame.Empty())
            {
                _camera.Read(frame);
                if (frame.Empty())
                    return;
            }

            var bmp = MatToBitmapSource(frame);
            if (bmp != null)
                ImgFoto.Source = bmp;
        }
        catch (Exception ex)
        {
            DetenerCamara();
            MessageBox.Show($"Error al leer cámara: {ex.Message}", "Cámara", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnDetenerCamara_Click(object sender, RoutedEventArgs e)
    {
        DetenerCamara();
    }

    private void DetenerCamara()
    {
        _cameraRunning = false;
        _cameraTimer?.Stop();
        _cameraTimer = null;
        _camera?.Release();
        _camera?.Dispose();
        _camera = null;

        if (BtnIniciarCamara != null) BtnIniciarCamara.IsEnabled = true;
        if (BtnDetenerCamara != null) BtnDetenerCamara.IsEnabled = false;
        if (BtnTomarFoto != null) BtnTomarFoto.IsEnabled = false;
    }

    private async void BtnTomarFoto_Click(object sender, RoutedEventArgs e)
    {
        if (_camera == null || !_cameraRunning) return;

        if (string.IsNullOrEmpty(_dniActual))
        {
            MostrarNotificacion("Ingrese un DNI antes de capturar la foto", false);
            return;
        }

        if (!await PermitirCapturaInscripcionAsync()) return;
        using var frame = new Mat();

        bool ok = false;
        for (int i = 0; i < 5; i++)
        {
            _camera.Read(frame);
            if (!frame.Empty())
            {
                ok = true;
                break;
            }
            System.Threading.Thread.Sleep(50);
        }

        if (!ok)
        {
            MostrarNotificacion("No se pudo capturar el frame de la cámara", false);
            return;
        }

        // Codificar en máxima calidad (95) para Full HD sin pérdida visible
        var jpegParams = new[] { new ImageEncodingParam(ImwriteFlags.JpegQuality, 95) };
        Cv2.ImEncode(".jpg", frame, out var jpgBytes, jpegParams);
        _fotoBytes = jpgBytes;
        LogConsola($"Foto capturada: {frame.Width}×{frame.Height} → {jpgBytes.Length / 1024:0}KB (JPG 95%)");

        // Mostrar la foto capturada inmediatamente
        ImgFoto.Source = MatToBitmapSource(frame);

        ActualizarEstadoGuardar();

        // Enviar a backend institucional de fotos inmediatamente
        LogConsola($"Enviando foto a backend institucional de fotos ({_fotoBytes.Length} bytes)...");
        BtnTomarFoto.IsEnabled = false;
        BtnTomarFoto.Content = "Enviando...";

        var dniFoto = _dniActual;
        try
        {
            var uploadResult = await _backend.UploadFotoAsync(dniFoto, _idProcesoSeleccionado, _fotoBytes);
            LogConsola($"Respuesta: {uploadResult}");

            using var upDoc = JsonDocument.Parse(uploadResult);
            var upRoot = upDoc.RootElement;
            var uploadOk = upRoot.TryGetProperty("status", out var st) && st.GetString() == "ok";

            if (uploadOk)
            {
                if (!upRoot.TryGetProperty("foto", out var fotoRecord) || !fotoRecord.TryGetProperty("id", out var idElement)
                    || !idElement.TryGetInt32(out var uploadedFotoId) || uploadedFotoId <= 0)
                    throw new InvalidDataException("La API aceptó la foto, pero no devolvió un ID válido en foto.id.");
                _fotoIds[2] = _fotoIds[1];
                _fotoIds[1] = _fotoIds[0];
                _fotoIds[0] = uploadedFotoId;
                var rutaRecortada = upRoot.TryGetProperty("foto", out var fotoEl)
                    && fotoEl.TryGetProperty("ruta_foto_recortada", out var ruta)
                        ? ruta.GetString() : "?";
                LogConsola($"✅ Foto procesada. Recorte: {rutaRecortada}");
                MostrarNotificacion("Foto procesada correctamente", true);

                // La API termina el procesamiento antes de responder a la subida.
                byte[]? fotoProcesada = null;
                try { fotoProcesada = await _backend.GetFotoAsync(_dniActual); }
                catch (Exception ex) { LogConsola($"No se pudo descargar la foto procesada: {ex.Message}"); }
                if (fotoProcesada != null && fotoProcesada.Length > 0)
                {
                    LogConsola($"✅ Foto procesada recibida ({fotoProcesada.Length} bytes)");
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.StreamSource = new MemoryStream(fotoProcesada);
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.EndInit();
                    bmp.Freeze();

                    // Mostrar en los thumbnails (desplazar)
                    ImgThumb3.Source = ImgThumb2.Source;
                    ImgThumb2.Source = ImgThumb1.Source;
                    ImgThumb1.Source = bmp;

                    // Mostrar botones de eliminar donde hay foto
                    ActualizarVisibilidadEliminar();
                }
                else
                {
                    ImgThumb3.Source = ImgThumb2.Source;
                    ImgThumb2.Source = ImgThumb1.Source;
                    ImgThumb1.Source = ImgFoto.Source;
                    ActualizarVisibilidadEliminar();
                    LogConsola("⚠ No se pudo obtener la foto procesada");
                }
            }
            else
            {
                var errMsg = (upRoot.TryGetProperty("error", out var err)
                    ? err.GetString()
                    : upRoot.TryGetProperty("msg", out var msg) ? msg.GetString() : null) ?? "Error desconocido";
                LogConsola($"❌ Foto rechazada: {errMsg}");
                MostrarNotificacion(errMsg, false);
            }
        }
        catch (Exception ex)
        {
            LogConsola($"❌ Error al enviar foto: {ex.Message}");
            MostrarNotificacion($"Error: {ex.Message}", false);
        }
        finally
        {
            ActualizarEstadoBotonesPorDni();
            BtnTomarFoto.Content = "Capturar";
        }
    }

    // ===== Notificaciones =====

    private void MostrarNotificacion(string mensaje, bool exito)
    {
        var border = new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(
                exito ? System.Windows.Media.Color.FromRgb(0x18, 0x18, 0x18) : System.Windows.Media.Color.FromRgb(0x18, 0x18, 0x18)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 10, 16, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Effect = (System.Windows.Media.Effects.Effect)FindResource("CardShadow"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top
        };

        border.Child = new TextBlock
        {
            Text = mensaje,
            Foreground = System.Windows.Media.Brushes.White,
            FontSize = 13,
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 300
        };

        // Buscar el panel principal para mostrar la notificación flotante
        var parent = this.Parent as System.Windows.Controls.Panel;
        if (parent == null)
        {
            // Si no hay panel padre, usar un Popup
            var popup = new System.Windows.Controls.Primitives.Popup
            {
                Child = border,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Top,
                HorizontalOffset = -320,
                VerticalOffset = 60,
                IsOpen = true,
                StaysOpen = false
            };
            Task.Delay(4000).ContinueWith(_ => Dispatcher.Invoke(() => popup.IsOpen = false));
        }
        else
        {
            // Asegurar que se vea encima
            Panel.SetZIndex(border, 9999);
            parent.Children.Add(border);

            // Auto-eliminar después de 4 segundos
            Task.Delay(4000).ContinueWith(_ =>
            {
                Dispatcher.Invoke(() =>
                {
                    if (parent.Children.Contains(border))
                        parent.Children.Remove(border);
                });
            });
        }
    }

    // ===== Utilidad: Mat → BitmapSource =====

    private static BitmapSource? MatToBitmapSource(Mat mat)
    {
        if (mat == null || mat.Empty())
            return null;

        using var bgra = new Mat();
        Cv2.CvtColor(mat, bgra, ColorConversionCodes.BGR2BGRA);

        var width = bgra.Width;
        var height = bgra.Height;
        if (width == 0 || height == 0)
            return null;

        // Use the Mat step (bytes per row) — safer than width * channels
        var stride = (int)bgra.Step();
        var expected = height * stride;
        var pixels = new byte[expected];

        // Data pointer may be null if mat is empty; use Data to get IntPtr
        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);

        var bitmap = BitmapSource.Create(width, height, 96, 96,
            System.Windows.Media.PixelFormats.Bgra32, null, pixels, stride);
        bitmap.Freeze();
        return bitmap;
    }

    // ===== Sección 4: Ver fotos anteriores =====

    private void ActualizarVisibilidadEliminar()
    {
        BtnEliminarFoto1.Visibility = App.UserRol == 1 && _fotoIds[0] is > 0 && ImgThumb1.Source != null ? Visibility.Visible : Visibility.Collapsed;
        BtnEliminarFoto2.Visibility = App.UserRol == 1 && _fotoIds[1] is > 0 && ImgThumb2.Source != null ? Visibility.Visible : Visibility.Collapsed;
        BtnEliminarFoto3.Visibility = App.UserRol == 1 && _fotoIds[2] is > 0 && ImgThumb3.Source != null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BtnEliminarFoto1_Click(object sender, RoutedEventArgs e)
    {
        await EliminarFotoThumbnail(1);
    }

    private async void BtnEliminarFoto2_Click(object sender, RoutedEventArgs e)
    {
        await EliminarFotoThumbnail(2);
    }

    private async void BtnEliminarFoto3_Click(object sender, RoutedEventArgs e)
    {
        await EliminarFotoThumbnail(3);
    }

    private async Task EliminarFotoThumbnail(int numero)
    {
        if (InscripcionBloqueada)
        {
            return;
        }
        if (string.IsNullOrEmpty(_dniActual))
        {
            MostrarNotificacion("Ingrese un DNI primero", false);
            return;
        }

        if (App.UserRol != 1)
        {
            MostrarNotificacion("Solo el rol institucional 1 puede eliminar fotos", false);
            return;
        }
        var img = numero switch { 1 => ImgThumb1, 2 => ImgThumb2, 3 => ImgThumb3, _ => null };
        if (img == null || img.Source == null)
        {
            MostrarNotificacion($"No hay foto {numero} para eliminar", false);
            return;
        }

        var confirm = MessageBox.Show($"¿Eliminar la foto {numero} del DNI {_dniActual} en backend institucional de fotos?",
                        "Confirmar", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        LogConsola($"Eliminando foto {numero} de backend institucional de fotos...");

        try
        {
            var fotoId = _fotoIds[numero - 1];
            if (fotoId is null or <= 0)
                throw new InvalidOperationException("No se encontró el ID de esta foto. Vuelva a consultar el DNI.");
            var eliminado = await _backend.DeleteFotoAsync(fotoId.Value);

            if (eliminado)
            {
                // Desplazar thumbnails hacia atrás
                if (numero == 1)
                {
                    ImgThumb1.Source = ImgThumb2.Source;
                    ImgThumb2.Source = ImgThumb3.Source;
                    ImgThumb3.Source = null;
                    _fotoIds[0] = _fotoIds[1]; _fotoIds[1] = _fotoIds[2]; _fotoIds[2] = null;
                }
                else if (numero == 2)
                {
                    ImgThumb2.Source = ImgThumb3.Source;
                    ImgThumb3.Source = null;
                    _fotoIds[1] = _fotoIds[2]; _fotoIds[2] = null;
                }
                else
                {
                    ImgThumb3.Source = null;
                    _fotoIds[2] = null;
                }

                ActualizarVisibilidadEliminar();

                LogConsola($"✅ Foto {numero} eliminada");
                MostrarNotificacion("Foto eliminada del servidor", true);
            }
            else
            {
                LogConsola($"⚠ No se pudo eliminar la foto {numero}");
                MostrarNotificacion("No se pudo eliminar del servidor", false);
            }
        }
        catch (Exception ex)
        {
            LogConsola($"❌ Error al eliminar foto {numero}: {ex.Message}");
            MostrarNotificacion($"Error: {ex.Message}", false);
        }
    }

    private async void BtnVerFotos_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_dniActual))
        {
            MostrarNotificacion("Ingrese un DNI primero", false);
            return;
        }

        LogConsola($"Obteniendo foto procesada de backend institucional de fotos para DNI {_dniActual}...");

        try
        {
            var fotoBytes = await _backend.GetFotoAsync(_dniActual);

            if (fotoBytes == null || fotoBytes.Length == 0)
            {
                LogConsola("No hay foto procesada en el servidor para este DNI");
                MostrarNotificacion("No hay foto procesada en el servidor", false);
                return;
            }

            LogConsola($"Foto procesada recibida ({fotoBytes.Length} bytes)");

            var win = new System.Windows.Window
            {
                Title = $"Foto procesada - DNI: {_dniActual}",
                Width = 600,
                Height = 550,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = System.Windows.Window.GetWindow(this),
                Background = (System.Windows.Media.Brush)FindResource("BgMainBrush")
            };

            var panel = new StackPanel { Margin = new Thickness(20) };

            // Header
            panel.Children.Add(new TextBlock
            {
                Text = "📸 Foto procesada (con recorte y marca de agua)",
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary"),
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                Margin = new Thickness(0, 0, 0, 12)
            });

            // Imagen
            var img = new Image
            {
                Stretch = System.Windows.Media.Stretch.Uniform,
                MaxHeight = 380,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = new MemoryStream(fotoBytes);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            img.Source = bitmap;
            panel.Children.Add(img);

            // Botón eliminar
            var btnEliminar = new Button
            {
                Content = "🗑 Eliminar foto del servidor",
                Style = (Style)FindResource("BtnDanger"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 16, 0, 0),
                Padding = new Thickness(20, 8, 20, 8)
            };

            if (App.UserRol != 1) btnEliminar.Visibility = Visibility.Collapsed;
            btnEliminar.Click += async (_, _) =>
            {
                if (InscripcionBloqueada)
                {
                    return;
                }
                var confirm = MessageBox.Show("¿Eliminar esta foto del servidor?",
                    "Confirmar", MessageBoxButton.YesNo, MessageBoxImage.Question);

                if (confirm != MessageBoxResult.Yes) return;

                LogConsola("Eliminando foto de backend institucional de fotos...");
                btnEliminar.IsEnabled = false;
                btnEliminar.Content = "⏳ Eliminando...";

                try
                {
                    var fotoId = _fotoIds[0];
                    if (fotoId is null or <= 0)
                        throw new InvalidOperationException("No se encontró el ID de esta foto. Vuelva a consultar el DNI.");
                    var eliminado = await _backend.DeleteFotoAsync(fotoId.Value);
                    if (eliminado)
                    {
                        LogConsola("✅ Foto eliminada del servidor");
                        MostrarNotificacion("Foto eliminada del servidor", true);
                        ImgThumb1.Source = ImgThumb2.Source;
                        ImgThumb2.Source = ImgThumb3.Source;
                        ImgThumb3.Source = null;
                        _fotoIds[0] = _fotoIds[1]; _fotoIds[1] = _fotoIds[2]; _fotoIds[2] = null;
                        ActualizarVisibilidadEliminar();
                        win.Close();
                    }
                    else
                    {
                        LogConsola("⚠ No se pudo eliminar (HTTP no exitoso)");
                        MostrarNotificacion("No se pudo eliminar del servidor", false);
                    }
                }
                catch (Exception ex)
                {
                    LogConsola($"❌ Error al eliminar: {ex.Message}");
                    MostrarNotificacion($"Error: {ex.Message}", false);
                }
                finally
                {
                    btnEliminar.IsEnabled = true;
                    btnEliminar.Content = "🗑 Eliminar foto del servidor";
                }
            };

            panel.Children.Add(btnEliminar);

            win.Content = panel;
            win.PreviewKeyDown += (__,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) win.Close(); }; win.ShowDialog();
        }
        catch (Exception ex)
        {
            LogConsola($"Error al obtener foto: {ex.Message}");
            MostrarNotificacion($"Error: {ex.Message}", false);
        }
    }

    // ===== Sección 5: Guardar registro =====

    private void ActualizarEstadoGuardar()
    {
        // Huella derecha
        var huellaOk = _huellaBytes != null;
        LblEstadoHuella.Text = huellaOk ? "Realizado" : "Pendiente";
        LblEstadoHuella.Foreground = huellaOk
            ? (System.Windows.Media.Brush)FindResource("Success")
            : (System.Windows.Media.Brush)FindResource("TextSecondary");
        DotHuellaDer.Fill = huellaOk
            ? (System.Windows.Media.Brush)FindResource("Success")
            : (System.Windows.Media.Brush)FindResource("TextTertiary");

        // Huella izquierda
        var huellaIzqOk = _huellaIzqBytes != null;
        LblEstadoHuellaIzq.Text = huellaIzqOk ? "Realizado" : "Pendiente";
        LblEstadoHuellaIzq.Foreground = huellaIzqOk
            ? (System.Windows.Media.Brush)FindResource("Success")
            : (System.Windows.Media.Brush)FindResource("TextSecondary");
        DotHuellaIzq.Fill = huellaIzqOk
            ? (System.Windows.Media.Brush)FindResource("Success")
            : (System.Windows.Media.Brush)FindResource("TextTertiary");

        // Fotografía
        var fotoOk = _fotoBytes != null;
        LblEstadoFoto.Text = fotoOk ? "Realizado" : "Pendiente";
        LblEstadoFoto.Foreground = fotoOk
            ? (System.Windows.Media.Brush)FindResource("Success")
            : (System.Windows.Media.Brush)FindResource("TextSecondary");
        DotFoto.Fill = fotoOk
            ? (System.Windows.Media.Brush)FindResource("Success")
            : (System.Windows.Media.Brush)FindResource("TextTertiary");

        BtnGuardar.IsEnabled = !InscripcionBloqueada && !_verificandoInscripcion && (huellaOk || fotoOk || huellaIzqOk);
    }

    private async void BtnGuardar_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_dniActual) || _dniActual.Length != 8)
        {
            MostrarNotificacion("Ingresa DNI (8 dígitos) antes de guardar", false);
            TxtDni.Focus();
            LogConsola("Guardar: ingrese un DNI primero");
            return;
        }

        if (!await PermitirCapturaInscripcionAsync()) return;
        BtnGuardar.IsEnabled = false;
        BtnGuardar.Content = "Guardando...";

        LogConsola($"=== Guardar todo — DNI: {_dniActual} | Proceso: {_idProcesoSeleccionado} | Etapa: {_etapaSeleccionada} ===");

        var mensajes = new List<string>();
        var todoOk = true;

        if (string.IsNullOrWhiteSpace(_dedoSeleccionado))
        {
            System.Windows.MessageBox.Show("Seleccione el dedo (obligatorio)", "Validación", MessageBoxButton.OK, MessageBoxImage.Warning);
            LogConsola("❌ Guardar cancelado: dedo no seleccionado");
            BtnGuardar.IsEnabled = true;
            BtnGuardar.Content = "Guardar todo";
            return;
        }
        var dedoNorm = _dedoSeleccionado.Replace("í", "i").ToLowerInvariant();

        bool huboObservada = false;
        // 1. Huella derecha - respetar checks tal cual (si una_huella_por_dedo=true, 409 y solo avisa)
        if (_huellaBytes != null)
        {
            bool bloquearChk = ChkBloquearInconsistentes.IsChecked == true;
            bool observarChk = ChkObservarInconsistentes.IsChecked == true;
            bool bloquear = bloquearChk;
            bool observar = observarChk;
            LogConsola($"Enviando huella derecha ({_huellaBytes.Length} bytes) dedo={dedoNorm} bloquear={bloquear} observar={observar}...");
            try
            {
                var result = await _backend.SaveRegistroAsync(_dniActual, _idProcesoSeleccionado, _etapaSeleccionada, _huellaBytes, "derecha", dedoNorm, 500, bloquear, observar);
                LogConsola($"Respuesta v2: {result}");
                string estado = "";
                string estadoCons = "";
                try
                {
                    var rEl = JsonDocument.Parse(result).RootElement;
                    if (rEl.TryGetProperty("message", out var m)) estado = m.GetString() ?? "";
                    if (rEl.TryGetProperty("estado_consistencia", out var ec)) estadoCons = ec.GetString() ?? "";
                    if (rEl.TryGetProperty("estado", out var e2) && string.IsNullOrWhiteSpace(estadoCons)) estadoCons = e2.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(estado)) estado = estadoCons;
                } catch { }
                var combinado = $"{estado} {estadoCons}";
                var isObservado = combinado.Contains("observado", StringComparison.OrdinalIgnoreCase);
                var inconsistente = combinado.Contains("inconsistente", StringComparison.OrdinalIgnoreCase);
                if (isObservado)
                {
                    LogConsola($"Huella derecha guardada como OBSERVADA: {estado}");
                    mensajes.Add("Huella derecha guardada — observada (requiere revisión)");
                    huboObservada = true;
                    MostrarResultadoComparacion("Observada — requiere revisión", estado, false, "der");
                    MostrarModalHuellaObservadaGuardada("derecha", dedoNorm, "Tu huella derecha se guardó como observada. Por favor acércate a un administrador para que la revise en 👁 Observadas.");
                }
                else if (inconsistente)
                {
                    LogConsola("Huella - INCONSISTENTE derecha");
                    mensajes.Add("Huella derecha: inconsistente");
                    todoOk = false;
                    MostrarResultadoComparacion("Huella inconsistente", estado, false, "der");
                }
                else
                {
                    LogConsola("Huella derecha guardada");
                    mensajes.Add("Huella derecha guardada");
                }
                // Si incluir observadas está activo, verificar si esta huella coincide con alguna observada de otro estudiante
                if (ChkIncluirObservadas.IsChecked == true)
                {
                    try
                    {
                        var check = await _backend.CompareGlobalAsync(_huellaBytes, incluirObservadas: true);
                        var cj = JsonDocument.Parse(check).RootElement;
                        if (cj.GetProperty("matched").GetBoolean())
                        {
                            var regObs = cj.GetProperty("registro");
                            int pidObs = GetIntSafe(regObs, "persona_id");
                            var curPid = await _backend.GetPersonaIdByDniAsync(_dniActual);
                            if (pidObs != 0 && curPid != pidObs && await _backend.PersonaTieneObservadasAsync(pidObs))
                            {
                                string dniObs = regObs.TryGetProperty("dni", out var _dObs) ? _dObs.GetString() ?? "" : "";
                                MostrarModalObservada(pidObs, $"Coincide con observadas de {dniObs} (derecha)");
                            }
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                var msgLow = ex.Message.ToLowerInvariant();
                // 409 = ya existe huella — seguro: NO se guarda, modal grande (panel es casi invisible)
                if (ex.Message.Contains("409") || msgLow.Contains("ya existe una huella"))
                {
                    var bonito = $"Ya existe un registro para mano derecha - {dedoNorm} en este proceso (DNI {_dniActual}).\nNo se puede registrar otra huella. Un administrador debe eliminarla u observarla primero.\nRevisa “Información existente” y la foto arriba.";
                    LogConsola($"Huella derecha 409 (no guardada): {ex.Message}");
                    mensajes.Add("Huella derecha — ya existe (no guardada)");
                    todoOk = false;
                    MostrarResultadoComparacion("Ya existe registro", bonito, false, "der");
                    try { MostrarModalYaExiste("derecha", dedoNorm, bonito); } catch { }
                }
                else if (ex.Message.Contains("422") && msgLow.Contains("inconsistente"))
                {
                    LogConsola($"Huella derecha bloqueada por inconsistencia: {ex.Message}");
                    mensajes.Add("Huella derecha no guardada — bloqueada por inconsistencia");
                    todoOk = false;
                    try { MostrarVentanaInconsistente("derecha", dedoNorm, 0, ex.Message); } catch { }
                    MostrarResultadoComparacion("Bloqueada — inconsistente", ex.Message, false, "der");
                }
                else if (ex.Message.Contains("127.0.0.1:8080") || msgLow.Contains("denegó") || msgLow.Contains("no se puede establecer"))
                {
                    string? tplB64=null, firma=null; string? pngPath=null;
                    try { var tpl = Services.LocalMatcherService.Extract(_huellaBytes); tplB64 = Services.LocalMatcherService.ToBase64(tpl); firma = Services.LocalMatcherService.ComputeFirma(tplB64); } catch {}
                    try { var dir = Services.DesktopStorage.FingerprintCache; System.IO.Directory.CreateDirectory(dir); pngPath = System.IO.Path.Combine(dir, $"offline_{_dniActual}_der_{DateTime.Now:yyyyMMdd_HHmmss}.png"); await Services.LocalCrypto.WriteEncryptedAsync(pngPath, _huellaBytes); } catch {}
                    try { await App.Sqlite.UpsertPostulanteAsync(_dniActual, TxtNombres.Text, TxtApellidos.Text, _idProcesoSeleccionado); await App.Sqlite.AddHuellaAsync(_dniActual, _idProcesoSeleccionado, _etapaSeleccionada, "derecha", dedoNorm, "pendiente_sync", pngPath, tplB64, firma); await App.Sqlite.AddOutboxAsync(Guid.NewGuid().ToString(), _dniActual, _idProcesoSeleccionado, _etapaSeleccionada, "derecha", dedoNorm, pngPath); await App.Sqlite.LogAsync("enroll_offline", _dniActual, $"derecha {dedoNorm} proceso {_idProcesoSeleccionado} firma {firma?.Substring(0,8)}"); } catch {}
                    LogConsola($"Modo offline — huella derecha guardada local SourceAFIS (pendiente sync) firma {firma?.Substring(0,8)}");
                    mensajes.Add("Huella derecha guardada local (offline SourceAFIS, pendiente sincronizar)");
                }
                else
                {
                    LogConsola($"❌ Huella derecha: {ex.Message}");
                    mensajes.Add($"❌ Huella derecha: {ex.Message}");
                    todoOk = false;
                }
            }
        }
        else
        {
            LogConsola("Huella derecha: no capturada, se omite");
        }

        // 2. Huella izquierda - respetar checks tal cual
        if (_huellaIzqBytes != null)
        {
            bool bloquearChk2 = ChkBloquearInconsistentes.IsChecked == true;
            bool observarChk2 = ChkObservarInconsistentes.IsChecked == true;
            bool bloquear2 = bloquearChk2;
            bool observar2 = observarChk2;
            LogConsola($"Enviando huella izquierda ({_huellaIzqBytes.Length} bytes) dedo={dedoNorm} bloquear={bloquear2} observar={observar2}...");
            try
            {
                var result = await _backend.SaveRegistroAsync(_dniActual, _idProcesoSeleccionado, _etapaSeleccionada, _huellaIzqBytes, "izquierda", dedoNorm, 500, bloquear2, observar2);
                LogConsola($"Respuesta v2: {result}");
                string estado = "";
                string estadoCons = "";
                try
                {
                    var rEl = JsonDocument.Parse(result).RootElement;
                    if (rEl.TryGetProperty("message", out var m)) estado = m.GetString() ?? "";
                    if (rEl.TryGetProperty("estado_consistencia", out var ec)) estadoCons = ec.GetString() ?? "";
                    if (rEl.TryGetProperty("estado", out var e2) && string.IsNullOrWhiteSpace(estadoCons)) estadoCons = e2.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(estado)) estado = estadoCons;
                } catch { }
                var combinado = $"{estado} {estadoCons}";
                var isObservado = combinado.Contains("observado", StringComparison.OrdinalIgnoreCase);
                var inconsistente = combinado.Contains("inconsistente", StringComparison.OrdinalIgnoreCase);
                if (isObservado)
                {
                    LogConsola($"Huella izquierda guardada como OBSERVADA: {estado}");
                    mensajes.Add("Huella izquierda guardada — observada (requiere revisión)");
                    huboObservada = true;
                    MostrarResultadoComparacion("Observada — requiere revisión", estado, false, "izq");
                    MostrarModalHuellaObservadaGuardada("izquierda", dedoNorm, "Tu huella izquierda se guardó como observada. Por favor acércate a un administrador para que la revise en 👁 Observadas.");
                }
                else if (inconsistente)
                {
                    LogConsola("Huella izquierda: inconsistente");
                    mensajes.Add("Huella izquierda: inconsistente");
                    todoOk = false;
                    MostrarResultadoComparacion("Huella inconsistente", estado, false, "izq");
                }
                else
                {
                    LogConsola("Huella izquierda guardada");
                    mensajes.Add("Huella izquierda guardada");
                }
                if (ChkIncluirObservadas.IsChecked == true)
                {
                    try
                    {
                        var check = await _backend.CompareGlobalAsync(_huellaIzqBytes, incluirObservadas: true);
                        var cj = JsonDocument.Parse(check).RootElement;
                        if (cj.GetProperty("matched").GetBoolean())
                        {
                            var regObs = cj.GetProperty("registro");
                            int pidObs = GetIntSafe(regObs, "persona_id");
                            var curPid = await _backend.GetPersonaIdByDniAsync(_dniActual);
                            if (pidObs != 0 && curPid != pidObs && await _backend.PersonaTieneObservadasAsync(pidObs))
                            {
                                string dniObs = regObs.TryGetProperty("dni", out var _dObs) ? _dObs.GetString() ?? "" : "";
                                MostrarModalObservada(pidObs, $"Coincide con observadas de {dniObs} (izquierda)");
                            }
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                var msgLow2 = ex.Message.ToLowerInvariant();
                if (ex.Message.Contains("409") || msgLow2.Contains("ya existe una huella"))
                {
                    var bonito2 = $"Ya existe un registro para mano izquierda - {dedoNorm} en este proceso (DNI {_dniActual}).\nNo se puede registrar otra huella. Un administrador debe eliminarla u observarla primero.\nRevisa “Información existente” y la foto arriba.";
                    LogConsola($"Huella izquierda 409 (no guardada): {ex.Message}");
                    mensajes.Add("Huella izquierda — ya existe (no guardada)");
                    todoOk = false;
                    MostrarResultadoComparacion("Ya existe registro", bonito2, false, "izq");
                    try { MostrarModalYaExiste("izquierda", dedoNorm, bonito2); } catch { }
                }
                else if (ex.Message.Contains("422") && msgLow2.Contains("inconsistente"))
                {
                    LogConsola($"Huella izquierda bloqueada por inconsistencia: {ex.Message}");
                    mensajes.Add("Huella izquierda no guardada — bloqueada por inconsistencia");
                    todoOk = false;
                    try { MostrarVentanaInconsistente("izquierda", dedoNorm, 0, ex.Message); } catch { }
                    MostrarResultadoComparacion("Bloqueada — inconsistente", ex.Message, false, "izq");
                }
                else if (ex.Message.Contains("127.0.0.1:8080") || msgLow2.Contains("denegó") || msgLow2.Contains("no se puede establecer"))
                {
                    string? tplB64=null, firma=null; string? pngPath2=null;
                    try { var tpl = Services.LocalMatcherService.Extract(_huellaIzqBytes); tplB64 = Services.LocalMatcherService.ToBase64(tpl); firma = Services.LocalMatcherService.ComputeFirma(tplB64); } catch {}
                    try { var dir2 = Services.DesktopStorage.FingerprintCache; System.IO.Directory.CreateDirectory(dir2); pngPath2 = System.IO.Path.Combine(dir2, $"offline_{_dniActual}_izq_{DateTime.Now:yyyyMMdd_HHmmss}.png"); await Services.LocalCrypto.WriteEncryptedAsync(pngPath2, _huellaIzqBytes); } catch {}
                    try { await App.Sqlite.UpsertPostulanteAsync(_dniActual, TxtNombres.Text, TxtApellidos.Text, _idProcesoSeleccionado); await App.Sqlite.AddHuellaAsync(_dniActual, _idProcesoSeleccionado, _etapaSeleccionada, "izquierda", dedoNorm, "pendiente_sync", pngPath2, tplB64, firma); await App.Sqlite.AddOutboxAsync(Guid.NewGuid().ToString(), _dniActual, _idProcesoSeleccionado, _etapaSeleccionada, "izquierda", dedoNorm, pngPath2); await App.Sqlite.LogAsync("enroll_offline", _dniActual, $"izquierda {dedoNorm} proceso {_idProcesoSeleccionado} firma {firma?.Substring(0,8)}"); } catch {}
                    LogConsola($"Modo offline — huella izquierda guardada local SourceAFIS (pendiente sync) firma {firma?.Substring(0,8)}");
                    mensajes.Add("Huella izquierda guardada local (offline SourceAFIS, pendiente sincronizar)");
                }
                else
                {
                    LogConsola($"❌ Huella izquierda: {ex.Message}");
                    mensajes.Add($"❌ Huella izquierda: {ex.Message}");
                    todoOk = false;
                }
            }
        }
        else
        {
            LogConsola("Huella izquierda: no capturada, se omite");
        }

        // 3. Foto — ya se envió al capturar, solo registrar
        if (_fotoBytes != null)
        {
            LogConsola("Foto: ya enviada al servidor al capturar");
            mensajes.Add("Foto (enviada al capturar)");
        }
        else
        {
            LogConsola("Foto: no capturada, se omite");
        }

        // Si hubo observada, agregar instrucción extra
        if (huboObservada)
            mensajes.Add("→ Acércate a un administrador para revisión en 👁 Observadas");

        // Mostrar resultado
        PanelResultadoFinal.Visibility = Visibility.Visible;
        TxtResultadoFinal.Text = string.Join("\n", mensajes);
        // Si hubo observada, usar color ámbar aunque todoOk sea true
        if (huboObservada)
            TxtResultadoFinal.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD9,0x77,0x06));
        else
            TxtResultadoFinal.Foreground = todoOk
                ? (System.Windows.Media.Brush)FindResource("Success")
                : (System.Windows.Media.Brush)FindResource("Danger");

        LogConsola(huboObservada ? "=== Guardado con observación — requiere revisión admin ===" : todoOk ? "=== Todo guardado correctamente ===" : "=== Guardado completado con errores ===");
        LogConsola("");

        BtnGuardar.IsEnabled = true;
        BtnGuardar.Content = "Guardar todo";

        // Limpiar todo para la siguiente persona solo si no hubo observada (para que vea el mensaje)
        if (todoOk && !huboObservada)
        {
            LimpiarTodo();
        }
        else if (huboObservada)
        {
            // Mantener panel visible unos segundos, no limpiar automático — el usuario limpia manual o registra siguiente DNI
            LogConsola("Huella observada guardada correctamente — visible en 👁 Observadas (revisa como admin).");
        }
    }

    private void LimpiarTodo()
    {
        LogConsola("Limpiando formulario para la siguiente persona...");

        // Mantener la cámara encendida para el siguiente registro.

        // Limpiar imágenes
        ImgFoto.Source = null;
        ImgHuella.Source = null;
        ImgHuellaIzq.Source = null;
        ImgHuellaPreview.Source = null;
        ImgThumb1.Source = null;
        ImgThumb2.Source = null;
        ImgThumb3.Source = null;
        Array.Clear(_fotoIds, 0, _fotoIds.Length);
        SetBorderFingerprint(BorderHuella, null);
        SetBorderFingerprint(BorderHuellaIzq, null);
        ActualizarVisibilidadEliminar();

        // Limpiar datos
        _huellaBytes = null;
        _huellaIzqBytes = null;
        _fotoBytes = null;
        _dniActual = "";

        TxtDni.Text = "";
        TxtNombres.Text = "";
        TxtApellidos.Text = "";

        // Limpiar resultado de comparación
        PanelResultadoBio.Visibility = Visibility.Collapsed;
        EmptyResultado.Visibility = Visibility.Visible;
        TxtResultadoBio.Text = "";
        TxtResultadoBioDetail.Text = "";

        // Limpiar registros existentes
        ListaRegistros.Children.Clear();
        PanelExistente.Visibility = Visibility.Collapsed;

        // Limpiar resultado final
        PanelResultadoFinal.Visibility = Visibility.Collapsed;
        TxtResultadoFinal.Text = "";

        // Deshabilitar botones de comparación global
        BtnCompareGlobal.IsEnabled = false;
        BtnCompareGlobalIzq.IsEnabled = false;

        // Actualizar estado
        ActualizarEstadoGuardar();
        ActualizarContexto();

        LogConsola("Formulario limpio. Listo para la siguiente persona.");
        Dispatcher.BeginInvoke(new Action(() => TxtDni.Focus()));
    }

    // ===== Consola de depuración =====

    private void LogConsola(string mensaje)
    {
        if (TxtConsola == null) return;

        var timestamp = DateTime.Now.ToString("HH:mm:ss");
        TxtConsola.Text += $"[{timestamp}] {mensaje}\n";
        ConsolaScroll?.ScrollToEnd();

        System.Diagnostics.Debug.WriteLine(mensaje);
    }

    private void BtnLimpiarConsola_Click(object sender, RoutedEventArgs e)
    {
        TxtConsola.Text = "";
    }

    private void BtnCopiarConsola_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrEmpty(TxtConsola.Text))
            {
                System.Windows.Clipboard.SetText(TxtConsola.Text);
                LogConsola("Consola copiada al portapapeles");
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"No se pudo copiar: {ex.Message}");
        }
    }

    private void MostrarVentanaInconsistente(string mano, string dedo, double puntaje, string mensaje)
    {
        var win = new System.Windows.Window
        {
            Title = "Huella inconsistente",
            Width = 480,
            Height = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = System.Windows.Window.GetWindow(this),
            Background = (System.Windows.Media.Brush)(System.Windows.Application.Current.TryFindResource("BgMainBrush") ?? System.Windows.Media.Brushes.White),
            ResizeMode = ResizeMode.NoResize
        };
        var outer = new System.Windows.Controls.StackPanel { Margin = new Thickness(24) };
        var header = new System.Windows.Controls.StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,0,0,12) };
        var titlePanel = new System.Windows.Controls.StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titlePanel.Children.Add(new System.Windows.Controls.TextBlock { Text = "Huella inconsistente — no se guardó", FontWeight = FontWeights.Bold, FontSize = 14, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7F,0x1D,0x1D)) });
        titlePanel.Children.Add(new System.Windows.Controls.TextBlock { Text = $"Mano: {mano}  •  Dedo: {dedo}  •  Puntaje: {puntaje:0.##}", FontSize = 11, Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0,2,0,0) });
        header.Children.Add(titlePanel);
        outer.Children.Add(header);
        outer.Children.Add(new System.Windows.Controls.Border { Height = 1, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE5,0xE7,0xEB)), Margin = new Thickness(0,0,0,12) });
        outer.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "La huella no coincide con las huellas anteriores de esta persona para la misma mano y dedo.",
            FontSize = 13, Foreground = System.Windows.Media.Brushes.Black, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,8)
        });
        outer.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = string.IsNullOrEmpty(mensaje) ? "Corrige la captura (limpia el sensor, presiona con firmeza y centra el dedo) y vuelve a intentar." : mensaje,
            FontSize = 12, Foreground = System.Windows.Media.Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,12)
        });
        var hint = new System.Windows.Controls.Border
        {
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF,0xFB,0xEB)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFE,0xF3,0xC7)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12,8,12,8), Margin = new Thickness(0,0,0,16)
        };
        hint.Child = new System.Windows.Controls.TextBlock
        {
            Text = "Con el bloqueo activo (check marcado) las huellas inconsistentes no se guardan. Desactívalo si deseas guardarlas de todos modos.",
            FontSize = 11, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x92,0x4E,0x0A)), TextWrapping = TextWrapping.Wrap
        };
        outer.Children.Add(hint);
        var btnPanel = new System.Windows.Controls.StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var btnDesactivar = new System.Windows.Controls.Button { Content = "Desactivar bloqueo", Padding = new Thickness(14,6,14,6), Margin = new Thickness(0,0,8,0) };
        var btnOk = new System.Windows.Controls.Button { Content = "Entendido", Padding = new Thickness(18,6,18,6), IsDefault = true };
        try { btnDesactivar.Style = (System.Windows.Style)FindResource("BtnSecondary"); btnOk.Style = (System.Windows.Style)FindResource("BtnPrimary"); } catch { }
        btnDesactivar.Click += (_,__) => { ChkBloquearInconsistentes.IsChecked = false; win.Close(); };
        btnOk.Click += (_,__) => win.Close();
        btnPanel.Children.Add(btnDesactivar);
        btnPanel.Children.Add(btnOk);
        outer.Children.Add(btnPanel);
        win.Content = outer;
        win.PreviewKeyDown += (__,ev) => { if (ev.Key == System.Windows.Input.Key.Escape) win.Close(); }; win.ShowDialog();
    }
}

public class ComboBoxItemProceso
{
    public int Value { get; set; }
    public string Label { get; set; } = "";
    public override string ToString() => Label;
}

public class ComboBoxItemCamara
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public override string ToString() => Name;
}
