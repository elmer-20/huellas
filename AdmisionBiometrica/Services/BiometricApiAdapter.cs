using System.Threading.Tasks;
using AdmisionBiometrica.Contracts;
namespace AdmisionBiometrica.Services;
public class BiometricApiAdapter : IBiometricApi
{
    private readonly BackendService _backend;
    public BiometricApiAdapter() { _backend = new BackendService(); }
    public Task<string> EnrollAsync(string doc, int proc, string etapa, string mano, string dedo, byte[] img)
        => _backend.SaveRegistroAsync(doc, proc, etapa, img, mano, dedo);
    public Task<string> GetProcesosAsync() => _backend.GetProcesosV2Async();
}
