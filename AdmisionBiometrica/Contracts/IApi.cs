using System.Threading.Tasks;
namespace AdmisionBiometrica.Contracts;
public interface IBiometricApi { Task<string> EnrollAsync(string doc, int proc, string etapa, string mano, string dedo, byte[] img); Task<string> GetProcesosAsync(); }
public interface ILocalStore { Task UpsertPersonaAsync(Models.Persona p); Task<List<Models.Huella>> GetHuellasAsync(string doc, string mano, string dedo); }
public interface IMatcher { double Match(string tpl1, string tpl2); string Extract(byte[] img); }
public interface IConnectivityMonitor { bool IsOnline { get; } event Action<bool> Changed; }
public interface ISyncOrchestrator { Task SyncAsync(); }
