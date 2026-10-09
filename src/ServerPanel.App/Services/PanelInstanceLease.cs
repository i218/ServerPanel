using System.Security.Cryptography;
using System.Text;

namespace ServerPanel.App.Services;

public sealed class PanelInstanceLease : IDisposable
{
    private readonly Mutex _mutex;
    private PanelInstanceLease(Mutex mutex) => _mutex = mutex;

    public static PanelInstanceLease? TryAcquire(string? name = null)
    {
        name ??= @"Local\ServerPanel-" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(Environment.UserDomainName + "\\" + Environment.UserName)));
        var mutex = new Mutex(false, name);
        try
        {
            bool acquired;
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (acquired) return new PanelInstanceLease(mutex);
            mutex.Dispose();
            return null;
        }
        catch { mutex.Dispose(); throw; }
    }

    public void Dispose()
    {
        _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
