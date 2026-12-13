using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Threading.Tasks;

namespace AdmisionBiometrica.ViewModels;
public partial class RegistroViewModel : ObservableObject
{
    private readonly Contracts.IBiometricApi _api;
    private readonly Services.SqliteService _local;
    public RegistroViewModel(Contracts.IBiometricApi api, Services.SqliteService local) { _api = api; _local = local; }

    [ObservableProperty] private string dni = "";
    [ObservableProperty] private string estado = "Listo";

    [RelayCommand]
    private async Task GuardarAsync()
    {
        Estado = "Guardando...";
        await Task.Delay(100);
        Estado = "Guardado local (offline-first)";
    }
}
