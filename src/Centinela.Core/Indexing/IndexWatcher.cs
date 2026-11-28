using System.Collections.Concurrent;
using Centinela.Core.Util;

namespace Centinela.Core.Indexing;

/// <summary>
/// Vigila las raíces con FileSystemWatcher y aplica los cambios al índice en lotes.
/// Si el búfer del vigilante se desborda, reescanea solo esa raíz.
/// Toda escritura a la base de datos ocurre en un único hilo propio.
/// </summary>
public sealed class IndexWatcher : IDisposable
{
    private readonly FileIndexer _indexer;
    private readonly List<(string Root, FileSystemWatcher W)> _watchers = [];
    private readonly ConcurrentDictionary<string, string> _pendingPaths = new(StringComparer.OrdinalIgnoreCase); // path -> root
    private readonly ConcurrentDictionary<string, byte> _pendingRescans = new(StringComparer.OrdinalIgnoreCase);
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _worker;
    private readonly TimeSpan _debounce;
    private volatile bool _stopping;

    /// <summary>Si devuelve true, los cambios se acumulan pero no se procesan (modo silencio, REAPER abierto...).</summary>
    public Func<string, bool> IsRootPaused { get; set; } = _ => false;

    public event Action<string>? Log;
    public event Action? Applied;
    public long AppliedCount;

    public IndexWatcher(FileIndexer indexer, IEnumerable<string> roots, TimeSpan? debounce = null)
    {
        _indexer = indexer;
        _debounce = debounce ?? TimeSpan.FromSeconds(2);
        foreach (var r in roots.Select(PathUtil.Normalize).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(r)) continue;
            var w = new FileSystemWatcher(r)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
            };
            var root = r;
            w.Created += (_, e) => Enqueue(e.FullPath, root);
            w.Changed += (_, e) => Enqueue(e.FullPath, root);
            w.Deleted += (_, e) => Enqueue(e.FullPath, root);
            w.Renamed += (_, e) => { Enqueue(e.OldFullPath, root); Enqueue(e.FullPath, root); };
            w.Error += (_, e) =>
            {
                Log?.Invoke($"Vigilante de {root}: {e.GetException().Message}. Reescaneo de esa raíz.");
                _pendingRescans[root] = 0;
                _signal.Set();
            };
            _watchers.Add((r, w));
        }
        _worker = new Thread(Loop) { IsBackground = true, Name = "Centinela.IndexWatcher", Priority = ThreadPriority.BelowNormal };
    }

    public IReadOnlyList<string> Roots => _watchers.Select(w => w.Root).ToList();

    public void Start()
    {
        foreach (var (_, w) in _watchers) w.EnableRaisingEvents = true;
        _worker.Start();
    }

    /// <summary>Pide reprocesar una raíz (p. ej., al salir del modo silencio).</summary>
    public void Kick() => _signal.Set();

    private void Enqueue(string path, string root)
    {
        if (_indexer.IsExcludedPath(path)) return;
        _pendingPaths[path] = root;
        _signal.Set();
    }

    private void Loop()
    {
        while (!_stopping)
        {
            _signal.WaitOne(TimeSpan.FromSeconds(30));
            if (_stopping) break;
            Thread.Sleep(_debounce); // agrupa ráfagas (p. ej. descomprimir un zip)
            try { Flush(); }
            catch (Exception ex) { Log?.Invoke("Error aplicando cambios al índice: " + ex.Message); }
        }
    }

    private void Flush()
    {
        var changed = false;
        foreach (var root in _pendingRescans.Keys.ToList())
        {
            if (IsRootPaused(root)) continue;
            _pendingRescans.TryRemove(root, out _);
            var st = _indexer.FullScan(root);
            Log?.Invoke($"Reescaneo {root}: {st.Entries} entradas, {st.Removed} eliminadas, {st.ElapsedMs} ms");
            foreach (var p in _pendingPaths.Where(kv => kv.Value.Equals(root, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList())
                _pendingPaths.TryRemove(p, out _);
            changed = true;
        }

        foreach (var (path, root) in _pendingPaths.ToArray())
        {
            if (IsRootPaused(root)) continue;
            if (!_pendingPaths.TryRemove(path, out _)) continue;
            try
            {
                _indexer.Refresh(path, root);
                Interlocked.Increment(ref AppliedCount);
                changed = true;
            }
            catch (IOException) { _pendingPaths[path] = root; } // archivo en uso: se reintenta en la próxima pasada
            catch (UnauthorizedAccessException) { }
        }
        if (changed) Applied?.Invoke();
    }

    public void Dispose()
    {
        _stopping = true;
        _signal.Set();
        foreach (var (_, w) in _watchers) w.Dispose();
        if (_worker.IsAlive) _worker.Join(TimeSpan.FromSeconds(5));
        _signal.Dispose();
    }
}
