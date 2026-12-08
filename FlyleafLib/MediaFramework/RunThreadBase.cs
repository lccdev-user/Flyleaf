namespace FlyleafLib.MediaFramework;

public abstract class RunThreadBase : NotifyPropertyChanged
{
    Status _Status = Status.Stopped;
    public Status               Status          {
        get => _Status;
        set
        {
            lock (lockStatus)
            {
                if (CanTrace && _Status != Status.QueueFull && value != Status.QueueFull && _Status != Status.QueueEmpty && value != Status.QueueEmpty)
                    Log.Trace($"{_Status} -> {value}");

                _Status = value;
            }
        }
    }
    public bool                 IsRunning       {
        get
        {
            bool ret = false;
            lock (lockStatus) ret = thread != null && thread.IsAlive && Status != Status.Paused;
            return ret;
        }
    }

    public bool                 Disposed        { get; protected set; } = true;
    public int                  UniqueId        { get; protected set; } = -1;
    public bool                 PauseOnQueueFull{ get; set; }

    protected volatile bool     CriticalArea;
    protected Thread            thread;
    protected AutoResetEvent    threadARE       = new(false);
    protected string            threadName      {
        get => _threadName;
        set
        {
            _threadName = value;
            Log = new(("[#" + UniqueId + "]").PadRight(8, ' ') + $" [{threadName}] ");
        }
    }
    string _threadName;

    internal LogHandler         Log;
    internal object             lockActions     = new();
    internal object             lockStatus      = new();

    public RunThreadBase(int uniqueId = -1)
        => UniqueId = uniqueId == -1 ? GetUniqueId() : uniqueId;

    public void Pause()
    {
        lock (lockActions)
        {
            lock (lockStatus)
            {
                PauseOnQueueFull = false;

                if (Disposed || thread == null || !thread.IsAlive || Status == Status.Stopping || Status == Status.Stopped || Status == Status.Ended || Status == Status.Pausing || Status == Status.Paused) return;
                Status = Status.Pausing;
            }
            while (Status == Status.Pausing) Thread.Sleep(5);
        }
    }
    public void Start()
    {
        lock (lockActions)
        {
            int retries = 1;
            while (thread != null && thread.IsAlive && CriticalArea)
            {
                Thread.Sleep(5); // use small steps to re-check CriticalArea (demuxer can have 0 packets again after processing the received ones)
                retries++;
                if (retries > 16)
                {
                    if (CanTrace) Log.Trace($"Start() exhausted");
                    return;
                }
            }

            EndLeftoverThread();

            lock (lockStatus)
            {
                if (Disposed) return;

                PauseOnQueueFull = false;

                while (Status == Status.Draining) Thread.Sleep(3);
                while (Status == Status.Stopping) Thread.Sleep(3);
                while (Status == Status.Pausing)  Thread.Sleep(3);

                if (Status == Status.Ended) return;

                if (Status == Status.Paused)
                {
                    threadARE.Set();
                    while (Status == Status.Paused) Thread.Sleep(3);
                    return;
                }

                if (thread != null && thread.IsAlive) return; // might re-check CriticalArea

                thread = new(Run)
                {
                    #if DEBUG
                    Name = $"[#{UniqueId}] [{threadName}]",
                    #endif
                    IsBackground= true,
                };
                Status = Status.Running;
                thread.Start();
                while (!thread.IsAlive) { if (CanTrace) Log.Trace("Waiting thread to come up"); Thread.Sleep(3); }
            }
        }
    }
    public void Stop()
    {
        lock (lockActions)
        {
            bool leftover;
            lock (lockStatus)
            {
                PauseOnQueueFull = false;

                if (Disposed || thread == null || !thread.IsAlive || Status == Status.Stopping) return;
                leftover = Status == Status.Stopped || Status == Status.Ended;
            }

            // Outside lockStatus: the thread takes it on its way out.
            if (leftover)
            {
                EndLeftoverThread();
                return;
            }

            lock (lockStatus)
            {
                if (Disposed || thread == null || !thread.IsAlive || Status == Status.Stopping || Status == Status.Stopped || Status == Status.Ended) return;
                if (Status == Status.Pausing) while (Status != Status.Pausing) Thread.Sleep(3);
                Status = Status.Stopping;
                threadARE.Set();
            }

            while (Status == Status.Stopping && thread != null && thread.IsAlive) Thread.Sleep(5);
        }
    }

    /// <summary>
    /// Ends a thread that is still alive although its status says Stopped or Ended. A status set from
    /// outside while the thread waits paused (e.g. a seek decoding on its own thread reaches the end of
    /// the codec) leaves it waiting for a signal nobody sends: Stop() and Pause() then return at once,
    /// and Start() skips it as running, so no frame ever comes again. Ended is kept, as it is true.
    /// Call with lockActions held and lockStatus free, as the thread takes it on its way out.
    /// </summary>
    void EndLeftoverThread()
    {
        Thread leftover;
        lock (lockStatus)
        {
            if (thread == null || !thread.IsAlive || (Status != Status.Stopped && Status != Status.Ended))
                return;

            leftover = thread;
        }

        // A thread that has just ended its loop is on its way out and sets the status itself.
        if (leftover.Join(20))
            return;

        bool ended;
        lock (lockStatus)
        {
            if (thread != leftover || !leftover.IsAlive || (Status != Status.Stopped && Status != Status.Ended))
                return;

            ended = Status == Status.Ended;
            if (CanWarn) Log.Warn($"Ending a thread still alive while {Status}");
            Status = Status.Stopping;
            threadARE.Set();
        }

        // A paused thread wakes at once; the limit only guards against one held up elsewhere.
        if (!leftover.Join(1000))
        {
            if (CanWarn) Log.Warn("Thread still alive after being told to stop");
            return;
        }

        Status = ended ? Status.Ended : Status.Stopped;
    }

    protected void Run()
    {
        if (CanDebug) Log.Debug($"Thread started ({Status})");

        do
        {
            RunInternal();

            if (Status == Status.Pausing)
            {
                threadARE.Reset();
                Status = Status.Paused;
                threadARE.WaitOne();
                if (Status == Status.Paused)
                {
                    if (CanDebug) Log.Debug($"{_Status} -> {Status.Running}");
                    _Status = Status.Running;
                }
            }

        } while (Status == Status.Running);

        if (Status != Status.Ended) Status = Status.Stopped;

        if (CanDebug) Log.Debug($"Thread stopped ({Status})");
    }
    protected abstract void RunInternal();
}

public enum Status
{
    Opening,

    Stopping,
    Stopped,

    Pausing,
    Paused,

    Running,
    QueueFull,
    QueueEmpty,
    Draining,

    Ended
}
