using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using AdmisionBiometrica.RedLocal;

namespace AdmisionBiometrica.Views;

public partial class LocalLanView : UserControl, IDisposable
{
    private readonly LocalLanService? _lan;
    private bool _busy;

    public LocalLanView()
    {
        InitializeComponent();
        if (!App.OfflineExamMode || App.OfflineExamPackage is not { } package)
        {
            EstadoRed.Text = "Este módulo solo está disponible al abrir el paquete local sin conexión.";
            Contenido.IsEnabled = false;
            return;
        }
        bool admin = App.UserRol == 1;
        _lan = new LocalLanService(package, admin);
        _lan.Changed += RefrescarVista;
        ServidorButton.Visibility = admin ? Visibility.Visible : Visibility.Collapsed;
        CentralCheck.Visibility = admin ? Visibility.Visible : Visibility.Collapsed;
        CompartirButton.Visibility = admin ? Visibility.Visible : Visibility.Collapsed;
        Usuarios.Visibility = admin ? Visibility.Visible : Visibility.Collapsed;
        Reportes.Visibility = admin ? Visibility.Visible : Visibility.Collapsed;
        EstadoRed.Text = $"Examen: {package.Info.Proceso}. Usuario: {App.UserName}. " +
            "Primero conecta Windows a la Wi-Fi/hotspot del administrador; después usa Conexión automática o elige un nodo.";
        RefrescarVista();
        Unloaded += (_, _) => _lan.Dispose();
    }

    private async Task EjecutarAsync(Func<Task> action)
    {
        if (_busy || _lan is null) return;
        _busy = true;
        Contenido.IsEnabled = false;
        Estado.Text = "Conectando...";
        try { await action(); }
        catch (Exception ex) { Estado.Text = ex.Message; }
        finally { _busy = false; Contenido.IsEnabled = true; RefrescarVista(); }
    }

    private void RefrescarVista()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(RefrescarVista); return; }
        if (_lan is null) return;
        string? selectedNode = (Nodos.SelectedItem as LocalLanNode)?.EquipoId;
        var nodes = _lan.Nodes;
        Nodos.ItemsSource = nodes;
        Nodos.SelectedItem = nodes.FirstOrDefault(n => n.EquipoId == selectedNode);
        Usuarios.ItemsSource = _lan.Clients;
        Reportes.ItemsSource = _lan.Reports;
        ServidorButton.Content = _lan.IsServer ? "Servidor local activo" : "Iniciar servidor local";
        EstadoRed.Text = _lan.ConnectedAddress is { } address
            ? $"Conectado a {address}. Wi-Fi de este equipo: {_lan.WifiState}."
            : _lan.IsServer
                ? $"Servidor activo. Esperando reportes. Wi-Fi de este equipo: {_lan.WifiState}."
                : $"Sin conexión a un administrador. La detección requiere la misma Wi-Fi/hotspot. Wi-Fi de este equipo: {_lan.WifiState}.";
    }

    private void Servidor_Click(object sender, RoutedEventArgs e)
    {
        if (_lan is null) return;
        try
        {
            _lan.StartServer(CentralCheck.IsChecked == true);
            Estado.Text = "Servidor iniciado. Si Windows pregunta, permite conexiones en redes privadas.";
            RefrescarVista();
        }
        catch (Exception ex) { Estado.Text = ex.Message; }
    }

    private void Detener_Click(object sender, RoutedEventArgs e)
    {
        _lan?.StopServer();
        Estado.Text = "Servidor local detenido.";
        RefrescarVista();
    }

    private void CentralCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_lan is null || !IsLoaded) return;
        try { _lan.SetCentral(CentralCheck.IsChecked == true); }
        catch (Exception ex) { Estado.Text = ex.Message; }
    }

    private async void Automatico_Click(object sender, RoutedEventArgs e) => await EjecutarAsync(async () =>
    {
        await _lan!.ConnectBestAsync();
        Estado.Text = "Conectado al nodo disponible con menor carga. Se enviaron los conteos de este equipo.";
    });

    private async void Seleccionado_Click(object sender, RoutedEventArgs e) => await EjecutarAsync(async () =>
    {
        if (Nodos.SelectedItem is not LocalLanNode node) throw new InvalidOperationException("Selecciona un administrador detectado.");
        await _lan!.ConnectAsync(node.Direccion, node.Puerto, App.UserRol == 1 && node.Central);
        Estado.Text = node.Central && App.UserRol == 1
            ? "Conectado y reportes de administrador centralizados."
            : "Conectado. Se enviaron los conteos de esta laptop.";
    });

    private async void Manual_Click(object sender, RoutedEventArgs e) => await EjecutarAsync(async () =>
    {
        string value = DireccionManual.Text.Trim();
        int port = 47841;
        int colon = value.LastIndexOf(':');
        if (colon > 0 && int.TryParse(value[(colon + 1)..], out int selectedPort))
        { port = selectedPort; value = value[..colon]; }
        await _lan!.ConnectAsync(value, port);
        Estado.Text = "Conectado manualmente. Se enviaron los conteos de esta laptop.";
    });

    private async void Compartir_Click(object sender, RoutedEventArgs e) => await EjecutarAsync(async () =>
    {
        if (Nodos.SelectedItem is not LocalLanNode node) throw new InvalidOperationException("Selecciona el servidor administrador que centralizará la información.");
        if (!node.Central) throw new InvalidOperationException("El administrador seleccionado no está marcado como centralizador.");
        await _lan!.ConnectAsync(node.Direccion, node.Puerto, shareAdminReports: true);
        Estado.Text = "Reportes de este administrador compartidos y combinados con el nodo central.";
    });

    public void Dispose()
    {
        if (_lan is null) return;
        _lan.Changed -= RefrescarVista;
        _lan.Dispose();
    }
}
