using System.Diagnostics;
using OpenCvSharp;
using Vanara.PInvoke;
using static System.Console;

namespace Fischless.GameCapture.BitBlt;

public class BitBltCapture : IGameCapture
{
    private const int RebuildFailureThreshold = 5;
    private const long RebuildCooldownMs = 500;

    public bool IsCapturing { get; private set; }
    private readonly Stopwatch _sizeCheckTimer = new();
    private readonly ReaderWriterLockSlim _lockSlim = new();
    private volatile nint _hWnd; // 需要加锁
    private BitBltSession? _session; // 需要加锁
    private RECT? _captureRect;

    private int _consecutiveFailures;
    private long _lastFailureRebuildTickMs;

    public void Dispose()
    {
        Stop();
        GC.SuppressFinalize(this);
    }

    public GameCaptureFrame? Capture() => Capture(false);

    public void Start(nint hWnd, Dictionary<string, object>? settings = null)
    {
        if (settings == null || !settings.TryGetValue("autoFixWin11BitBlt", out var value)) return;
        if (value is true)
        {
            BitBltRegistryHelper.SetDirectXUserGlobalSettings();
        }

        _lockSlim.EnterWriteLock();
        try
        {
            _hWnd = hWnd;
            if (_hWnd == IntPtr.Zero)
            {
                return;
            }

            _session?.Dispose();
            _session = null;
            Interlocked.Exchange(ref _consecutiveFailures, 0);
            IsCapturing = true;
        }
        finally
        {
            _lockSlim.ExitWriteLock();
        }

        CheckSession();
    }


    /// <summary>
    /// 检查窗口大小，如果改变则更新截图尺寸。
    /// </summary>
    private void CheckSession()
    {
        if (_lockSlim.WaitingWriteCount > 0 || !_lockSlim.TryEnterWriteLock(TimeSpan.FromSeconds(0.5)))
        {
            // 写锁持有只会有两种情况:start和CheckSession。无论哪一种都会检查&更新session。
            // 所以当有线程等待更新时，将直接返回
            return;
        }

        try
        {
            // 窗口状态变化可能会导致会话失效
            // 连续截图失败达到阈值时重置会话，避免偶发单帧失败频繁重建
            var failures = Volatile.Read(ref _consecutiveFailures);
            if (_session is not null && (_session.Invalid || failures >= RebuildFailureThreshold))
            {
                var nowMs = Environment.TickCount64;
                if (_session.Invalid || nowMs - _lastFailureRebuildTickMs >= RebuildCooldownMs)
                {
                    CaptureLogger.Log($"[BitBlt] 销毁旧会话并准备重建: invalid={_session.Invalid}, consecutiveFailures={failures}");
                    _session.Dispose();
                    _session = null;
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
                    _lastFailureRebuildTickMs = nowMs;
                }
            }

            if (User32.IsIconic(_hWnd) || !User32.GetClientRect(_hWnd, out var clientRect) || clientRect == default)
            {
                //    Debug.Fail("Failed to get client rectangle");
                // 窗口获取不到或者最小化
                if (_session is not null)
                {
                    CaptureLogger.Log("[BitBlt] 窗口客户区无效或已最小化，销毁会话");
                    _session.Dispose();
                    _session = null;
                }
                _captureRect = null;
                return;
            }

            var width = clientRect.right - clientRect.left;
            var height = clientRect.bottom - clientRect.top;
            DwmApi.DwmGetWindowAttribute<RECT>(_hWnd, DwmApi.DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, out var windowRect);
            var left = windowRect.Left;
            var top = windowRect.Top + windowRect.Height - clientRect.Height;
            var right = left + clientRect.Width;
            var bottom = top + clientRect.Height;
            _captureRect = new RECT(left, top, right, bottom);

            if (_session != null)
            {
                if (_session.Width == width && _session.Height == height)
                {
                    // 窗口大小没有改变
                    return;
                }

                // 窗口尺寸被改变，释放资源，然后重新创建会话
                CaptureLogger.Log($"[BitBlt] 窗口尺寸变化 ({_session.Width}x{_session.Height} -> {width}x{height})，销毁旧会话");
                _session.Dispose();
                _session = null;
            }

            _session = new BitBltSession(_hWnd, width, height);
            Interlocked.Exchange(ref _consecutiveFailures, 0);
            CaptureLogger.Log($"[BitBlt] 创建新会话: {width}x{height}");
        }
        catch (Exception e)
        {
            Error.WriteLine("[BitBlt]Failed to create session:{0}", e);
        }
        finally
        {
            _lockSlim.ExitWriteLock();
        }
    }

    /// <summary>
    /// 递归只尝试一次，会设置标志，正常调用置假即可
    /// </summary>
    /// <param name="recursive">递归标志</param>
    /// <returns>截图</returns>
    private GameCaptureFrame? Capture(bool recursive)
    {
        if (_hWnd == IntPtr.Zero || User32.IsIconic(_hWnd))
        {
            return null;
        }

        if (!_sizeCheckTimer.IsRunning)
        {
            _sizeCheckTimer.Start();
        }

        // 不会经常调整窗口尺寸的，所以隔一段时间检查一次就行
        // 仅当连续失败达到阈值时才立即触发检查重建
        if (Volatile.Read(ref _consecutiveFailures) >= RebuildFailureThreshold || _sizeCheckTimer.ElapsedMilliseconds > 1000)
        {
            _sizeCheckTimer.Reset();
            CheckSession();
        }

        try
        {
            _lockSlim.EnterReadLock();
            var mat = Capture0();
            var result = mat == null
                ? null
                : new GameCaptureFrame(mat, _captureRect);
            if (result is not null)
            {
                // 成功截图
                Interlocked.Exchange(ref _consecutiveFailures, 0);
                return result;
            }
            else
            {
                var failures = Interlocked.Increment(ref _consecutiveFailures);
                if (recursive || failures > 1) return result; // 非首次失败直接返回，达到阈值后下次再重建
            }
        }
        finally
        {
            if (_lockSlim.IsReadLockHeld)
            {
                _lockSlim.ExitReadLock();
            }
        }

        // 首次出现截图异常会跳到这里
        // 首次出现错误重试截图，尽可能不出现截图失败(递归)
        return Capture(true);
    }

    /// <summary>
    /// 截图功能的实现。需要加锁后调用，一般只由 Capture 方法调用。
    /// </summary>
    /// <returns></returns>
    private Mat? Capture0()
    {
        try
        {
            return _session?.GetImage();
        }
        catch (Exception e)
        {
            // 理论这里不应出现异常，除非窗口不存在了或者有什么bug
            Error.WriteLine("[BitBlt]Failed to capture image {0}", e);
            return null;
        }
    }

    public void Stop()
    {
        _lockSlim.EnterWriteLock();
        try
        {
            _hWnd = IntPtr.Zero;
            _sizeCheckTimer.Stop();
            if (_session != null)
            {
                CaptureLogger.Log("[BitBlt] Stop 停止捕获并销毁会话");
                _session.Dispose();
                _session = null;
            }

            _captureRect = null;
        }
        finally
        {
            _lockSlim.ExitWriteLock();
        }

        IsCapturing = false;
    }
}
