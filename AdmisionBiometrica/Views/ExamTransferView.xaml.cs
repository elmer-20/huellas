using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace AdmisionBiometrica.Views;

public partial class ExamTransferView : UserControl
{
    private readonly BackendService _backend;
    private bool _loadingProcesses;
    private ActiveProcess? _proceso;

    public sealed record Operador(string Usuario, string Nombre, string Rol, bool Activo)
    {
        public string Etiqueta => $"{Nombre} ({Usuario})";
    }

    public ExamTransferView(BackendService backend)
    {
        InitializeComponent();
        _backend = backend;
        Loaded += async (_, _) => await EjecutarAsync(CargarProcesosAsync);
    }

    private async Task EjecutarAsync(Func<Task> action)
    {
        if (App.UserRol != 1 || !Contenido.IsEnabled) return;
        Contenido.IsEnabled = false;
        Estado.Text = "Procesando…";
        try { await action(); }
        catch (Exception ex) { Estado.Text = ex.Message; }
        finally { Contenido.IsEnabled = true; }
    }

    private async Task CargarProcesosAsync()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(await _backend.GetProcesosV2Async());
        var processes = doc.RootElement.EnumerateArray()
            .Where(row => row.TryGetProperty("estado", out var state) && state.GetString() == "activo")
            .Select(row => new ActiveProcess(row.GetProperty("id").GetInt32(),
                row.GetProperty("codigo").ToString(), row.GetProperty("nombre").GetString() ?? ""))
            .ToArray();

        _loadingProcesses = true;
        try
        {
            ProcesoSelector.ItemsSource = processes;
            ProcesoSelector.SelectedItem = processes.FirstOrDefault(process => process.Id == ActiveProcess.Current?.Id)
                ?? processes.FirstOrDefault();
        }
        finally { _loadingProcesses = false; }

        if (ProcesoSelector.SelectedItem is ActiveProcess selected)
        {
            _proceso = selected;
            await CargarOperadoresAsync();
        }
        else
        {
            _proceso = null;
            Operadores.ItemsSource = OperadorImportacion.ItemsSource = null;
            Estado.Text = "No hay procesos activos habilitados en el servidor.";
        }
    }

    private async void ProcesoChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingProcesses || ProcesoSelector.SelectedItem is not ActiveProcess selected) return;
        _proceso = selected;
        await EjecutarAsync(CargarOperadoresAsync);
    }

    private async Task CargarOperadoresAsync()
    {
        if (_proceso is not { } process) return;
        var result = await _backend.ExamTransferAsync($"{process.Id}/operadores", HttpMethod.Get);
        var operadores = result.GetProperty("data").EnumerateArray().Select(row => new Operador(
            row.GetProperty("usuario").GetString()!, row.GetProperty("nombre").GetString()!,
            row.TryGetProperty("rol", out var role) ? role.GetString() ?? "operador" : "operador",
            row.GetProperty("activo").GetBoolean())).ToArray();
        Operadores.ItemsSource = operadores;
        OperadorImportacion.ItemsSource = operadores;
        Estado.Text = "";
    }

    private void SeleccionarOperador(object sender, SelectionChangedEventArgs e)
    {
        if (Operadores.SelectedItem is not Operador row) return;
        Usuario.Text = row.Usuario;
        Nombre.Text = row.Nombre;
        Activo.IsChecked = row.Activo;
        Rol.SelectedIndex = row.Rol == "administrador" ? 1 : 0;
        Clave.Clear();
    }

    private void Nuevo_Click(object sender, RoutedEventArgs e)
    {
        Operadores.SelectedItem = null;
        Usuario.Clear();
        Nombre.Clear();
        Clave.Clear();
        Activo.IsChecked = true;
        Rol.SelectedIndex = 0;
        Usuario.Focus();
    }

    private async void Guardar_Click(object sender, RoutedEventArgs e)
    {
        await EjecutarAsync(async () =>
        {
            if (_proceso is not { } process) throw new InvalidOperationException("Seleccione un proceso activo.");
            var user = Usuario.Text.Trim().ToLowerInvariant();
            if (!System.Text.RegularExpressions.Regex.IsMatch(user, @"^[a-z0-9][a-z0-9_.-]{1,63}$") || string.IsNullOrWhiteSpace(Nombre.Text))
                throw new InvalidOperationException("Complete el usuario local y el nombre del operador.");
            if (Clave.Password.Length is > 0 and < 5)
                throw new InvalidOperationException("La clave local debe tener al menos 5 caracteres.");
            await _backend.ExamTransferAsync($"{process.Id}/operadores/{Uri.EscapeDataString(user)}", HttpMethod.Put,
                new { nombre = Nombre.Text.Trim(), password = Clave.Password.Length == 0 ? null : Clave.Password,
                    rol = ((ComboBoxItem)Rol.SelectedItem).Tag.ToString(), activo = Activo.IsChecked == true });
            Clave.Clear();
            await CargarOperadoresAsync();
            Estado.Text = "Operador guardado.";
        });
    }

    private async void Descargar_Click(object sender, RoutedEventArgs e)
    {
        if (_proceso is not { } process) { Estado.Text = "Seleccione un proceso activo."; return; }
        var dialog = new SaveFileDialog { Filter = "Paquete ZIP (*.zip)|*.zip", FileName = $"Biometrico-Huellas-{process.Code}.zip" };
        if (dialog.ShowDialog() != true) return;
        await EjecutarAsync(async () =>
        {
            var result = await _backend.DownloadOfflineBundleAsync(process.Id, dialog.FileName);
            Estado.Text = $"Proceso {process.Name}. Paquete descargado. Usuarios: {result.Operadores}. Inscritos: {result.Inscritos}. Fotos: {result.Fotos}. Registros con huellas: {result.Huellas}. Imágenes originales: {result.Imagenes}.";
        });
    }

    private async void Importar_Click(object sender, RoutedEventArgs e)
    {
        if (_proceso is not { } process) { Estado.Text = "Seleccione un proceso activo."; return; }
        if (OperadorImportacion.SelectedItem is not Operador operador)
        {
            Estado.Text = "Selecciona al operador que generó el ZIP.";
            return;
        }
        var dialog = new OpenFileDialog { Title = "Selecciona el ZIP de huellas de examen del operador", Filter = "Huellas de examen (*.zip)|*.zip" };
        if (dialog.ShowDialog() != true) return;
        await EjecutarAsync(async () =>
        {
            var result = await _backend.UploadExamResultsAsync(process.Id, operador.Usuario, dialog.FileName);
            Estado.Text = $"{operador.Etiqueta}. Huellas nuevas: {result.GetProperty("huellas_nuevas")}. Duplicadas: {result.GetProperty("duplicadas")}. Rechazadas: {result.GetProperty("rechazadas")}.";
        });
    }

}
