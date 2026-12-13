using System.IO;
using System.Windows;
using System.Windows.Controls;
using AdmisionBiometrica.Services;
using Microsoft.Win32;

namespace AdmisionBiometrica.Views;

public partial class OfflinePreparationView : UserControl
{
    private ExamTransferPackage Package => App.OfflineExamPackage
        ?? throw new InvalidOperationException("No hay un padrón local abierto.");
    private List<OfflineDistributionWorkbook.Row> _validRows = new();
    private bool _busy;

    public OfflinePreparationView()
    {
        InitializeComponent();
        if (!App.OfflineExamMode || App.UserRol != 1)
            throw new InvalidOperationException("La preparación local está disponible solo para el administrador del paquete.");
        ProcesoLocal.Text = $"Proceso: {Package.Info.Proceso} · {Package.Count:N0} inscritos en el padrón";
        Loaded += (_, _) => { RefreshPostulantes(); RefreshCuentas(); };
    }

    private async Task Run(Func<Task> action)
    {
        if (_busy) return;
        _busy = true; Contenido.IsEnabled = false; Estado.Text = "Procesando…";
        try { await action(); }
        catch (Exception ex) { Estado.Text = ex.Message; }
        finally { Contenido.IsEnabled = true; _busy = false; }
    }

    private void RefreshPostulantes()
    {
        var rows = Package.GetCandidateSummaries();
        Postulantes.ItemsSource = rows;
        ConteoPostulantes.Text = $"Lista de postulantes inscritos: {rows.Count:N0}";
        ProcesoLocal.Text = $"Proceso: {Package.Info.Proceso} · {rows.Count:N0} inscritos en el padrón";
    }

    private void RefreshCuentas() => Cuentas.ItemsSource = Package.GetLocalOperators();

    private void SeleccionarPostulante(object sender, SelectionChangedEventArgs e)
    {
        if (Postulantes.SelectedItem is not ExamTransferPackage.CandidateSummary row) return;
        Dni.Text = row.Dni; Dni.IsReadOnly = true;
        Nombres.Text = row.Nombres; Programa.Text = row.Programa; Pabellon.Text = row.Pabellon; Aula.Text = row.Aula;
    }

    private void NuevoPostulante(object sender, RoutedEventArgs e)
    {
        Postulantes.SelectedItem = null; Dni.IsReadOnly = false;
        Dni.Clear(); Nombres.Clear(); Programa.Clear(); Pabellon.Clear(); Aula.Clear(); Dni.Focus();
    }

    private async void GuardarPostulante(object sender, RoutedEventArgs e) => await Run(() =>
    {
        bool create = !Dni.IsReadOnly;
        Package.SaveCandidate(Dni.Text.Trim(), Nombres.Text, Programa.Text, Pabellon.Text, Aula.Text, create);
        RefreshPostulantes();
        if (create) NuevoPostulante(sender, e);
        Estado.Text = create ? "Postulante agregado al padrón local." : "Datos del postulante actualizados.";
        return Task.CompletedTask;
    });

    private async void ImportarFotos(object sender, RoutedEventArgs e) => await Run(() =>
    {
        var dialog = new OpenFolderDialog { Title = "Selecciona la carpeta con fotos nombradas por DNI" };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        int count = Package.ImportPhotos(dialog.FolderName); RefreshPostulantes();
        Estado.Text = $"Fotos guardadas en el padrón local: {count}.";
        return Task.CompletedTask;
    });

    private async void ImportarHuellas(object sender, RoutedEventArgs e) => await Run(() =>
    {
        var dialog = new OpenFolderDialog { Title = "Selecciona la carpeta fingers del proceso o etapa" };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        int count = Package.ImportFingerprints(dialog.FolderName); RefreshPostulantes();
        Estado.Text = $"Huellas guardadas en el padrón local: {count}.";
        return Task.CompletedTask;
    });

    private async void CargarExcel(object sender, RoutedEventArgs e) => await Run(() =>
    {
        var dialog = new OpenFileDialog { Filter = "Excel (*.xlsx)|*.xlsx", Title = "Selecciona la distribución de aulas" };
        if (dialog.ShowDialog() != true) return Task.CompletedTask;
        var rows = OfflineDistributionWorkbook.Read(dialog.FileName);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var preview = new List<object>(); _validRows = new();
        foreach (var row in rows)
        {
            var errors = new List<string>();
            if (!ExamTransferPackage.IsDni(row.Dni)) errors.Add("DNI debe tener ocho dígitos.");
            if (!seen.Add(row.Dni)) errors.Add("DNI duplicado en el Excel.");
            if (row.Nombres.Length == 0) errors.Add("Faltan nombres completos.");
            if (row.Pabellon.Length == 0) errors.Add("Falta pabellón.");
            if (row.Aula.Length == 0) errors.Add("Falta aula.");
            if (row.Programa.Length == 0) errors.Add("Falta programa de estudios.");
            try
            {
                var person = Package.Find(row.Dni);
                if (!SameName(row.Nombres, person.Nombres)) errors.Add("Los nombres no corresponden al padrón.");
            }
            catch (InvalidOperationException) { errors.Add("DNI no inscrito en el padrón local."); }
            bool valid = errors.Count == 0;
            if (valid) _validRows.Add(row);
            preview.Add(new { Fila = row.Number, Dni = row.Dni, Nombres = row.Nombres, Programa = row.Programa,
                Pabellon = row.Pabellon, Aula = row.Aula, Error = valid ? "Válido" : string.Join(" | ", errors) });
        }
        FilasExcel.ItemsSource = preview;
        ResumenExcel.Text = $"{Path.GetFileName(dialog.FileName)} · {_validRows.Count} válidos · {rows.Count - _validRows.Count} con errores.";
        GuardarDistribucion.IsEnabled = _validRows.Count > 0;
        Estado.Text = "Vista previa lista. Confirma para guardar la distribución en el padrón local.";
        return Task.CompletedTask;
    });

    private async void ConfirmarExcel(object sender, RoutedEventArgs e) => await Run(() =>
    {
        if (_validRows.Count == 0) throw new InvalidOperationException("No hay filas válidas para guardar.");
        if (MessageBox.Show($"¿Guardar {_validRows.Count} asignaciones en el padrón local?", "Confirmar distribución",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return Task.CompletedTask;
        foreach (var row in _validRows) Package.UpdateAssignment(row.Dni, row.Programa, row.Pabellon, row.Aula);
        int count = _validRows.Count; _validRows.Clear(); GuardarDistribucion.IsEnabled = false;
        RefreshPostulantes(); Estado.Text = $"Distribución guardada localmente para {count} postulantes.";
        return Task.CompletedTask;
    });

    private void SeleccionarCuenta(object sender, SelectionChangedEventArgs e)
    {
        if (Cuentas.SelectedItem is not ExamTransferPackage.LocalOperator account) return;
        Usuario.Text = account.Usuario; Usuario.IsReadOnly = true; Nombre.Text = account.Nombre;
        ClaveActual.Clear(); ClaveNueva.Clear(); Rol.SelectedIndex = account.Rol == "administrador" ? 1 : 0;
        Activo.IsChecked = account.Activo;
    }

    private void NuevaCuenta(object sender, RoutedEventArgs e)
    {
        Cuentas.SelectedItem = null; Usuario.IsReadOnly = false;
        Usuario.Clear(); Nombre.Clear(); ClaveActual.Clear(); ClaveNueva.Clear();
        Rol.SelectedIndex = 0; Activo.IsChecked = true; Usuario.Focus();
    }

    private async void GuardarCuenta(object sender, RoutedEventArgs e) => await Run(() =>
    {
        Package.SaveLocalOperator(Usuario.Text, Nombre.Text, ClaveActual.Password, ClaveNueva.Password,
            ((ComboBoxItem)Rol.SelectedItem).Tag.ToString()!, Activo.IsChecked == true);
        ClaveActual.Clear(); ClaveNueva.Clear(); RefreshCuentas();
        Estado.Text = "Cuenta local guardada; estará incluida al exportar el paquete.";
        return Task.CompletedTask;
    });

    private async void ExportarPaquete(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "Paquete ZIP (*.zip)|*.zip", FileName = $"Biometrico-Huellas-{Package.Info.Codigo}.zip" };
        if (dialog.ShowDialog() != true) return;
        await Run(() =>
        {
            Package.ExportDistributionBundle(dialog.FileName);
            Estado.Text = "Paquete ZIP listo para repartir a los operadores.";
            return Task.CompletedTask;
        });
    }

    private static bool SameName(string left, string right)
    {
        static string Normalize(string value)
        {
            string decomposed = value.Trim().ToUpperInvariant().Normalize(System.Text.NormalizationForm.FormD);
            return string.Concat(decomposed.Where(character =>
                System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.NonSpacingMark
                && char.IsLetterOrDigit(character)));
        }
        return Normalize(left) == Normalize(right);
    }
}
