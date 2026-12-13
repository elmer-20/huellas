using System.Windows;
using System.Windows.Input;

namespace AdmisionBiometrica;

public partial class LoginWindow : Window
{
    public bool IsAuthenticated { get; private set; }
    public string AuthToken { get; private set; } = "";
    public string UserName { get; private set; } = "";
    public string UserEmail { get; private set; } = "";
    public string UserFoto { get; private set; } = "";
    public int UserRol { get; private set; } = 0;

    private readonly BackendService _backend;

    public LoginWindow()
    {
        InitializeComponent();
        _backend = new BackendService();
        TxtUsuario.Focus();
    }

    private void TxtUsuario_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TxtPassword.Focus();
            e.Handled = true;
        }
    }

    private void TxtPassword_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            BtnLogin_Click(sender, e);
            e.Handled = true;
        }
    }

    private async void BtnLogin_Click(object sender, RoutedEventArgs e)
    {
        string email = TxtUsuario.Text.Trim();
        string password = TxtPassword.Password;

        if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
        {
            MostrarError("Ingrese el correo registrado en Admisión y la contraseña.");
            return;
        }

        BtnLogin.IsEnabled = false;
        BtnLogin.Content = "⏳ Verificando...";

        try
        {
            var result = await _backend.LoginAsync(email, password);

            if (!result.Success)
            {
                MostrarError(result.Error);
                return;
            }

            // Permitir rol 2 (operador) y 1 (admin)
            if (result.IdRol != 2 && result.IdRol != 1)
            {
                MostrarError("Su rol no tiene permiso para acceder a este sistema");
                return;
            }

            _backend.SetAuthToken(result.Token);

            string? photoKeyWarning = null;
            App.PhotoPublicKeyRegistered = false;
            try
            {
                await _backend.RegisterPhotoPublicKeyAsync(email, password, result.Token);
                App.PhotoPublicKeyRegistered = true;
            }
            catch (System.Exception ex)
            {
                // No persistir contraseña ni clave privada en texto plano; informar solo el error del servicio.
                photoKeyWarning = $"No se pudo registrar la clave de fotos. La descarga de imágenes podría no estar disponible. {ex.Message}";
            }

            IsAuthenticated = true;
            AuthToken = result.Token;
            UserName = result.Nombre;
            UserEmail = result.Email;
            UserFoto = result.Foto;
            UserRol = result.IdRol;

            TxtPassword.Clear();
            _backend.Dispose();
            Close();
            if (photoKeyWarning != null)
                MessageBox.Show(photoKeyWarning, "Servicio de fotos", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (System.Exception ex)
        {
            MostrarError($"Error: {ex.Message}");
        }
        finally
        {
            BtnLogin.IsEnabled = true;
            BtnLogin.Content = "Iniciar sesión";
        }
    }

    private void MostrarError(string mensaje)
    {
        ErrorText.Text = mensaje;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        IsAuthenticated = false;
        Close();
    }

    private void BtnOperarExamen_Click(object sender, RoutedEventArgs e)
    {
        new Views.ExamOperatorWindow { Owner = this }.ShowDialog();
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
        base.OnMouseDown(e);
    }
}
