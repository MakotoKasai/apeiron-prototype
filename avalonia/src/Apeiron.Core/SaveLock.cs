using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Apeiron.Core;

/// <summary>ほかの画面かプロセスが、同じファイルを保存している。</summary>
public sealed class SaveBusyException : IOException;

/// <summary>
/// 同じファイルの保存を、画面とプロセスをまたいで 1 つずつに限る。持っている間だけ、そのファイルの
/// 一時ファイルを作る・消す・置き換えることができる。ファイルには残らず、強制終了すれば OS が外す。
/// 外部のエディタはこの約束に加わらないので、外部の変更は <see cref="SafeFile"/> が別に見つける。
/// </summary>
internal sealed class SaveLock : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);
    private static readonly HashSet<string> Held = [];

    private readonly Mutex _mutex;
    private readonly string _name;

    private SaveLock(Mutex mutex, string name) => (_mutex, _name) = (mutex, name);

    /// <summary>取ったスレッドで外すこと。待っても空かなければ <see cref="SaveBusyException"/>。</summary>
    public static SaveLock Acquire(string path)
    {
        var folder = RealPath(Path.GetDirectoryName(path)!);
        var key = Path.Combine(folder, Path.GetFileName(path)).ToUpperInvariant();
        var name = @"Global\apeiron-prototype-save-"
                   + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var mutex = new Mutex(initiallyOwned: false, name);
        try
        {
            bool entered;
            try { entered = mutex.WaitOne(Wait); }
            catch (AbandonedMutexException) { entered = true; } // 前の持ち主は強制終了した
            if (!entered) throw new SaveBusyException();
            lock (Held)
                if (Held.Add(name)) return new SaveLock(mutex, name);
            // 同じスレッドが保存の途中でもう一度保存しようとした。Mutex だけでは通ってしまう。
            mutex.ReleaseMutex();
            throw new SaveBusyException();
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (Held) Held.Remove(_name);
        _mutex.ReleaseMutex();
        _mutex.Dispose();
    }

    /// <summary>仮のドライブや短い名前など、別の書き方で開いた同じフォルダを 1 つの名前にそろえる。</summary>
    private static string RealPath(string folder)
    {
        if (!OperatingSystem.IsWindows()) return Path.GetFullPath(folder);
        const uint shareAll = 7, openExisting = 3, backupSemantics = 0x02000000;
        using var handle = CreateFile(folder, 0, shareAll, 0, openExisting, backupSemantics, 0);
        var buffer = new char[32768];
        var length = handle.IsInvalid ? 0
            : GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length)
            throw new IOException("フォルダの場所を確かめられません");
        return new string(buffer, 0, (int)length);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security,
        uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path,
        uint size, uint flags);
}
