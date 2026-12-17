using System.Diagnostics;
using Eto.Forms;
using vObjectPropertiesPlus.Helpers;

namespace vObjectPropertiesPlus.Views;

// Each request replaces the previous one. All Rhino reads stay on the UI thread.
internal sealed class SectionWork(string name)
{
  private const int BudgetMs = 4;
  private int _revision;
  private Func<Func<Task>, Task>? _read;
  internal bool Pending => _read != null;
  internal event Action<bool>? PendingChanged;

  internal void Request(Func<Func<Task>, Task>? read)
  {
    _revision++;
    bool wasPending = Pending;
    _read = read;
    if (Pending != wasPending) PendingChanged?.Invoke(Pending);
  }

  internal void Cancel() => Request(null);

  internal async Task RunAsync(Func<Task<bool>> resume)
  {
    if (_read is not { } read) return;
    int revision = _revision;
    var timer = Stopwatch.StartNew();
    var slice = Stopwatch.StartNew();
    double longest = 0;
    int yields = 0;
    async Task Checkpoint()
    {
      if (revision != _revision) throw new OperationCanceledException();
      if (slice.ElapsedMilliseconds < BudgetMs) return;
      longest = Math.Max(longest, slice.Elapsed.TotalMilliseconds);
      yields++;
      if (!await resume() || revision != _revision) throw new OperationCanceledException();
      slice.Restart();
    }

    try { await read(Checkpoint); }
    catch (OperationCanceledException) { return; } // A command can suspend the queue; a newer request replaces the old read.
    catch (Exception ex) { Log.Write("Selection", $"{name} refresh failed: {ex}"); }
    if (revision != _revision) return;
    Cancel();
    if (timer.ElapsedMilliseconds >= 20)
      Log.Write("SelectionTiming", $"{name}: total={timer.Elapsed.TotalMilliseconds:0.0}ms, yields={yields}, longest={Math.Max(longest, slice.Elapsed.TotalMilliseconds):0.0}ms");
  }
}

// All expensive sections share one queue so each gets a separate dispatcher turn.
internal sealed class SectionQueue(Func<Control, bool> visible, Func<Control?, Task<bool>> resume)
{
  private enum Priority { Visible, Offscreen, Collapsed }
  private sealed record Entry(Control Section, SectionWork Work, Func<bool> Collapsed)
  {
    internal bool Running { get; set; }
  }

  private readonly List<Entry> _sections = [];
  private bool _running;

  internal void Register(Control section, Control editor, SectionWork work, Func<bool> collapsed)
  {
    _sections.Add(new Entry(section, work, collapsed));
    work.PendingChanged += loading =>
    {
      editor.Enabled = !loading;
      if (editor.ControlObject is System.Windows.FrameworkElement element)
        EditorLoadingOverlay.Set(element, loading);
      if (loading) Schedule();
    };
  }

  internal void Cancel()
  {
    foreach (var item in _sections) item.Work.Cancel();
  }

  internal void Schedule()
  {
    if (_running || !_sections.Any(item => item.Work.Pending)) return;
    _running = true;
    System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
      System.Windows.Threading.DispatcherPriority.Background, new Action(() => _ = DrainAsync()));
  }

  private Priority Rank(Entry item) => item.Collapsed() ? Priority.Collapsed
    : visible(item.Section) ? Priority.Visible : Priority.Offscreen;

  private Entry? Next() => _sections.Where(item => item.Work.Pending && !item.Running).MinBy(Rank);

  // Recheck priorities after a gesture. Running readers stay on their checkpoint
  // while higher-priority readers finish, so expanding never restarts a read.
  private async Task<bool> ResumeReadAsync(Entry item)
  {
    while (await resume(item.Section))
    {
      if (!item.Work.Pending) return false;
      var priority = Rank(item);
      if (priority == Priority.Visible || Next() is not { } next || Rank(next) >= priority) return true;
      await RunAsync(next);
    }
    return false;
  }

  private async Task RunAsync(Entry item)
  {
    item.Running = true;
    try
    {
      if (Rank(item) == Priority.Visible || await ResumeReadAsync(item))
        await item.Work.RunAsync(() => ResumeReadAsync(item));
    }
    finally { item.Running = false; }
  }

  private async Task DrainAsync()
  {
    try
    {
      while (await resume(null) && Next() is { } item)
        await RunAsync(item);
    }
    catch (Exception ex) { Log.Write("Selection", $"Could not load selection editors: {ex}"); }
    finally { _running = false; }
  }
}
