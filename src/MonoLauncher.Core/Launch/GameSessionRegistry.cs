namespace MonoLauncher.Core.Launch;

/// <summary>
/// Process-wide list of running games so the live-log window, the instance page and the AI tools
/// all see the same sessions. Every mutation is marshalled through <see cref="Changed"/>; the
/// registry itself is a plain locked list, which keeps Core free of UI references.
/// </summary>
public static class GameSessionRegistry
{
    private static readonly List<GameSession> Sessions = new();
    private static readonly object Gate = new();

    /// <summary>Raised after any session is added or removed. Handlers must marshal to the UI thread.</summary>
    public static event Action? Changed;

    /// <summary>Raised for every line of every running game, including sessions started elsewhere.</summary>
    public static event Action<GameSession, GameLogLine>? LineAppended;

    public static void Register(GameSession session)
    {
        if (session is null) return;
        lock (Gate) Sessions.Add(session);
        session.LineAppended += line => LineAppended?.Invoke(session, line);
        Changed?.Invoke();
    }

    public static void Unregister(GameSession session)
    {
        if (session is null) return;
        bool removed;
        lock (Gate) removed = Sessions.Remove(session);
        if (removed) Changed?.Invoke();
    }

    public static IReadOnlyList<GameSession> Snapshot()
    {
        lock (Gate) return Sessions.ToArray();
    }

    public static bool Any
    {
        get { lock (Gate) return Sessions.Count > 0; }
    }

    public static int Count
    {
        get { lock (Gate) return Sessions.Count; }
    }

    /// <summary>The most recently started *live* session, or null. Used by the log window default.</summary>
    public static GameSession? Latest
    {
        get
        {
            GameSession[] all;
            lock (Gate) all = Sessions.ToArray();
            return all.Where(s => !s.HasExited).OrderByDescending(s => s.StartedAt).FirstOrDefault()
                   ?? all.OrderByDescending(s => s.StartedAt).FirstOrDefault();
        }
    }

    public static GameSession? ById(int processId)
    {
        GameSession[] all;
        lock (Gate) all = Sessions.ToArray();
        return all.FirstOrDefault(s => s.ProcessId == processId);
    }

    /// <summary>Kills every running game (the "close all" button on the instance page).</summary>
    public static void KillAll()
    {
        foreach (var session in Snapshot())
        {
            try { session.Kill(); } catch { }
        }
    }
}
