using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using VideoEditor.Core.Export;
using VideoEditor.Core.Ffmpeg;
using VideoEditor.Core.Logging;
using VideoEditor.Core.Models;
using VideoEditor.Core.Playback;
using VideoEditor.Core.Editing;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace VideoEditor.App.Preview;

/// <summary>
/// 預覽引擎。播放時由 LibVLC 解碼（影片與配樂各一個播放器），
/// 暫停與拖曳時由 FFmpeg 解出精確影格，因為 LibVLC 無法倒退逐格。
/// 倒放片段改播 FFmpeg 預先產生的倒放預覽檔；倒帶（往回播放）則由 FFmpeg 成批解出影格顯示，沒有聲音。
/// 執行緒：除了下面兩處，所有成員都只在 UI 執行緒使用。
/// (1) LibVLC 的影格回呼（<see cref="VlcVideoSink"/>）在 LibVLC 自己的執行緒上。
/// (2) 對 LibVLC 播放器的操作（播放、停止、跳轉、倍速）排進 <c>Enqueue</c> 的背景指令佇列，在執行緒池上依序執行
///     （同一時間只有一個指令在跑）。這些指令會碰 <c>_videoPlayer</c>、<c>_musicPlayer</c>、<c>_vlc</c>，
///     <c>PlayMedia</c> 還會讀 <c>PlaybackRate</c>；UI 執行緒同時也會讀 <c>_videoPlayer.Time</c>、設定播放器音量。
///     LibVLC 的播放器呼叫本身可以跨執行緒，<c>PlaybackRate</c> 是 int（讀寫不會撕裂），讀到稍舊的值無妨，
///     因為每次改倍速都會再排一個 SetRate 指令。需要在兩邊共用的狀態只有 <see cref="VideoEditor.Core.Playback.PendingSeek"/>，
///     它是專為這個用途寫成執行緒安全的。新增會被背景指令讀寫的欄位時要照這個標準檢查。
/// </summary>
public sealed class PreviewEngine : IDisposable
{
    private const int MaxPreviewLongSide = 1280;
    private const int FrameCacheCapacity = 64;
    private const long FirstFrameTimeoutMs = 1500;
    private const double VideoDriftLimitMs = 500;
    private const double MusicDriftLimitMs = 300;
    private const int ReverseProxyLongSide = 854;
    private const int RewindBatchFrames = 12;
    private const int MaxRewindSpeed = 8;
    private const int MaxPlaybackRate = 8;
    /// <summary>逐格移動時一次解出的格數。</summary>
    private const int StepBatchFrames = 12;
    /// <summary>逐格移動時，前方這幾格內有還沒解出的，就先解下一批。</summary>
    private const int StepPrefetchLead = 4;
    /// <summary>這個倍速以上靜音：LibVLC 高倍速的聲音斷斷續續，聽起來只是雜音。</summary>
    private const int MuteFromRate = 4;

    private readonly FrameExtractor _extractor;
    private readonly ReversePreviewCache _proxies;
    private readonly Dispatcher _dispatcher;
    private readonly LibVLC _vlc;
    private readonly MediaPlayer _videoPlayer;
    private readonly MediaPlayer _musicPlayer;
    private readonly VlcVideoSink _sink = new();
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private readonly Stopwatch _firstFrameWait = new();
    private readonly LruCache<(string Path, long Frame), RawFrame> _frames = new(FrameCacheCapacity);

    // LibVLC 的 Play/Stop 可能阻塞，全部排進單一背景佇列，依序執行。
    private Task _commands = Task.CompletedTask;
    // 配樂偏離時的跳轉：最多只有一個待執行，目標取執行當下最新的。
    private readonly PendingSeek _musicSeek = new();

    private Timeline _timeline = new();
    private WriteableBitmap? _bitmap;
    private MediaInfo? _surfaceMedia;
    private FrameTransform _surfaceTransform;
    private double _clockBase;
    private TimelineClip? _videoClip;
    private TimelineClip? _musicClip;
    private bool _waitingForFirstFrame;
    private long _framesAtSwitch;
    private bool _acceptVlcFrames;
    /// <summary>
    /// 一個待解的預覽影格。Batch 不為 null 時一次解出整批（逐格移動用）；Show 為 false 表示只是預先解好放進快取。
    /// </summary>
    private readonly record struct FrameRequest(MediaInfo Media, FrameTransform Transform, Size2 Size, double Fps, long Frame, long Request,
        (long Start, int Count)? Batch = null, bool Show = true);

    // 請求的排隊、插隊與是否顯示的規則在 Core 的 FrameRequestQueue（有單元測試），這裡只負責實際擷取與顯示。
    private readonly FrameRequestQueue<FrameRequest> _frameQueue = new();

    // 播放器時間 = 時間軸位置 - 片段起點 + _playerBase。一般片段為 SourceIn，倒放預覽檔為 0。
    private double _playerBase;
    private (TimelineClip Clip, Task<string> File, Size2 Size)? _proxyWait;

    private readonly DispatcherTimer _rewindTimer;
    private readonly Stopwatch _rewindClock = new();
    private double _rewindBase;
    private bool _rewindFetching;
    // 正在背景解出的圖片（路徑），避免播放或倒帶時同一張圖重複啟動 FFmpeg。
    private readonly HashSet<string> _stillsLoading = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>圖片只有一張畫面，快取鍵固定用第 0 格。</summary>
    private const long StillFrame = 0;
    /// <summary>播放時先解出接下來幾張圖片（見 PrefetchUpcomingStills）。</summary>
    private const int StillLookahead = 2;
    // 來源結尾附近解不出的影格；倒帶與逐格預先解碼暫時不再重試，過一段時間後才會再試（短暫的失敗不該永久標記）。
    private readonly MissingFrames<(string Path, long Frame)> _missingFrames = new();

    public PreviewEngine(FrameExtractor extractor, ReversePreviewCache proxies, Dispatcher dispatcher)
    {
        _extractor = extractor;
        _proxies = proxies;
        _dispatcher = dispatcher;
        _vlc = new LibVLC("--no-video-title-show", "--quiet");
        _videoPlayer = new MediaPlayer(_vlc);
        _musicPlayer = new MediaPlayer(_vlc);
        _sink.Attach(_videoPlayer);
        _sink.FrameAvailable = () => _dispatcher.BeginInvoke(PresentVlcFrame, DispatcherPriority.Render);
        _timer = new DispatcherTimer(DispatcherPriority.Render, _dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) => Tick();
        _rewindTimer = new DispatcherTimer(DispatcherPriority.Render, _dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        _rewindTimer.Tick += (_, _) => RewindTick();
    }

    public double Position { get; private set; }
    public bool IsPlaying { get; private set; }
    /// <summary>倒帶速度（1、2、4、8 倍）；0 表示沒有在倒帶。</summary>
    public int RewindSpeed { get; private set; }
    /// <summary>播放倍速（1、2、4、8）；快轉時大於 1。</summary>
    public int PlaybackRate { get; private set; } = 1;
    public bool IsFastForwarding => IsPlaying && PlaybackRate > 1;
    public bool IsRewinding => RewindSpeed > 0;
    public double Duration => _timeline.Duration;

    public event Action? PositionChanged;
    public event Action? PlayingChanged;
    /// <summary>
    /// 顯示的素材、畫面尺寸或旋轉鏡像改變。bitmap 為 null 表示時間軸空白處，顯示黑畫面。
    /// bitmap 是原始方向的畫面，旋轉與鏡像由畫面元件套用。
    /// </summary>
    public event Action<WriteableBitmap?, MediaInfo?, FrameTransform>? SurfaceChanged;
    public event Action<string>? Error;
    public event Action<string>? Status;

    public void Load(Timeline timeline, double position = 0)
    {
        Stop();
        _timeline = timeline;
        Seek(position);
    }

    public void Play()
    {
        StopRewind();
        if (IsPlaying || Duration <= 0) return;
        if (Position >= Duration - 0.01) Position = 0;
        IsPlaying = true;
        _acceptVlcFrames = true;
        // 保險：清掉可能殘留的「影格待處理」狀態，確保新影格會通知。
        _sink.ResetPending();
        _clockBase = Position;
        _videoClip = null;
        _musicClip = null;
        _waitingForFirstFrame = false;
        _clock.Restart();
        _timer.Start();
        PlayingChanged?.Invoke();
        Tick();
    }

    /// <summary>快轉：沒在播放時以 2 倍速開始，播放中再按一次加倍（最多 8 倍）。</summary>
    public void FastForward()
    {
        if (Duration <= 0) return;
        if (!IsPlaying) Play();
        if (!IsPlaying) return;
        SetRate(Math.Min(MaxPlaybackRate, PlaybackRate * 2));
    }

    /// <summary>J/K/L 的 L：沒在播放時以正常速度播放，播放中則加速。</summary>
    public void PlayOrFaster()
    {
        if (IsPlaying) FastForward();
        else Play();
    }

    private void SetRate(int rate)
    {
        if (rate == PlaybackRate) return;
        // 從目前位置以新倍速重新起算；等待第一格時時鐘本來就停著，不用動。
        if (!_waitingForFirstFrame)
        {
            _clockBase = Position;
            _clock.Restart();
        }
        PlaybackRate = rate;
        Enqueue(() =>
        {
            _videoPlayer.SetRate(rate);
            _musicPlayer.SetRate(rate);
        });
        PlayingChanged?.Invoke();
    }

    public void Pause()
    {
        if (!IsPlaying && !IsRewinding) return;
        Stop();
        ShowFrameAtPosition();
    }

    public void Toggle()
    {
        if (IsPlaying || IsRewinding) Pause();
        else Play();
    }

    /// <summary>倒帶：播放頭往回走。倒帶中再按一次加倍速度（最多 8 倍）。</summary>
    public void Rewind()
    {
        if (Duration <= 0) return;
        if (IsRewinding)
        {
            // 從目前位置以新速度重新起算。
            _rewindBase = Position;
            _rewindClock.Restart();
            RewindSpeed = Math.Min(MaxRewindSpeed, RewindSpeed * 2);
            PlayingChanged?.Invoke();
            return;
        }

        Stop();
        if (Position <= 0.01) Position = Duration;
        RewindSpeed = 1;
        _rewindBase = Position;
        _rewindClock.Restart();
        _rewindTimer.Start();
        PlayingChanged?.Invoke();
        RewindTick();
    }

    /// <summary>
    /// 時間軸編輯後呼叫：預先產生每個倒放片段的預覽檔，播放到該片段時就不必等待；
    /// 範圍已經改掉（修剪、刪除、取消倒放）的舊預覽檔則停止產生並刪除。
    /// </summary>
    public void SyncReverse(Timeline timeline) =>
        _proxies.Sync(timeline.VideoClips.Where(clip => clip.Reversed).Select(clip => new ReversePreviewRequest(
            clip.Media, clip.SourceIn, clip.SourceOut,
            FrameExtractor.PreviewSize(clip.Media.DisplayWidth, clip.Media.DisplayHeight, ReverseProxyLongSide))).ToList());

    /// <summary>移動播放頭。播放中拖曳會先暫停。</summary>
    public void Seek(double time) => SeekTo(time, 0);

    /// <summary>sourceStep 不為 0 表示是逐格移動，值為來源影格的移動方向，用來一次多解幾格。</summary>
    private void SeekTo(double time, int sourceStep)
    {
        Stop();
        Position = Math.Clamp(time, 0, Duration);
        PositionChanged?.Invoke();
        ShowFrameAtPosition(sourceStep);
    }

    public void StepFrame(int direction)
    {
        Stop();
        var clip = _timeline.VideoClipAt(Position);
        var fps = clip?.Media.EffectiveFrameRate ?? MediaInfo.DefaultFrameRate;
        if (clip == null)
        {
            Seek(Position + direction / fps);
            return;
        }
        // 倒放片段在時間軸上往後一格，是來源的前一格。
        var sourceStep = clip.Reversed ? -direction : direction;
        SeekTo(clip.ToTimelineTime((FrameMath.FrameIndex(clip.ToSourceTime(Position), fps) + sourceStep) / fps), sourceStep);
    }

    /// <summary>時間軸內容改變（拖曳、修剪、刪除）後，重畫目前位置的影格。</summary>
    /// <remarks>播放中（例如播放時把片段加入時間軸）會從同一位置繼續播放，而不是停下來。</remarks>
    public void Refresh()
    {
        var wasPlaying = IsPlaying;
        var rate = PlaybackRate;
        Seek(Math.Min(Position, Duration));
        if (!wasPlaying) return;
        Play();
        SetRate(rate);
    }

    private void Stop()
    {
        StopRewind();
        if (!IsPlaying) return;
        IsPlaying = false;
        _acceptVlcFrames = false;
        _timer.Stop();
        _clock.Stop();
        Enqueue(() =>
        {
            _videoPlayer.Stop();
            _musicPlayer.Stop();
        });
        _videoClip = null;
        _musicClip = null;
        if (_proxyWait != null)
        {
            // 等到一半就停下（暫停、移動播放頭、編輯時間軸）：「正在準備倒放預覽…」也要收掉，否則會一直留在狀態列。
            _proxyWait = null;
            Status?.Invoke("");
        }
        PlaybackRate = 1;
        PlayingChanged?.Invoke();
    }

    private void StopRewind()
    {
        if (!IsRewinding) return;
        RewindSpeed = 0;
        _rewindTimer.Stop();
        _rewindClock.Stop();
        PlayingChanged?.Invoke();
    }

    private void Tick()
    {
        if (!IsPlaying) return;
        if (_proxyWait is { } wait)
        {
            // 倒放預覽檔還在產生：時鐘停在片段起點，畫面維持不動。
            if (!wait.File.IsCompleted) return;
            _proxyWait = null;
            Enqueue(() => _musicPlayer.SetPause(false));
            if (wait.File.IsCanceled)
            {
                // 等待期間片段被修剪或刪除，這個預覽檔已經不需要了，不是錯誤。
                Status?.Invoke("");
                Pause();
                return;
            }
            if (!wait.File.IsCompletedSuccessfully)
            {
                var reason = wait.File.Exception?.InnerException is FfmpegException f ? f.Stderr : wait.File.Exception?.InnerException?.Message;
                Error?.Invoke($"無法產生倒放預覽：{reason}");
                Pause();
                return;
            }
            Status?.Invoke("");
            StartVideo(wait.Clip, wait.File.Result, _clockBase, 0, wait.Size);
        }

        if (_waitingForFirstFrame
            && (_sink.FramesDisplayed > _framesAtSwitch || _firstFrameWait.ElapsedMilliseconds > FirstFrameTimeoutMs))
        {
            // 新片段的第一格出現後，時鐘才繼續走，畫面和位置才不會錯開。
            _waitingForFirstFrame = false;
            _clock.Restart();
        }

        var position = PlaybackClock.Position(_clockBase, _clock.Elapsed.TotalSeconds, PlaybackRate, _waitingForFirstFrame);
        if (position >= Duration)
        {
            Stop();
            Position = Duration;
            PositionChanged?.Invoke();
            ShowFrameAtPosition();
            return;
        }

        UpdateVideo(position);
        // 還在等倒放預覽檔時不開始配樂：UpdateVideo 剛暫停了配樂，這裡再開始播的話，配樂會比畫面先跑。
        // 預覽檔好了之後，Tick 會再走到這裡，配樂才和畫面一起開始。
        if (_proxyWait == null) UpdateMusic(position);
        if (_waitingForFirstFrame) position = _clockBase;
        else position = FollowVideoClock(position);

        ApplyVolume(_videoPlayer, _videoClip, PlaybackRate);
        ApplyVolume(_musicPlayer, _musicClip, PlaybackRate);
        Position = position;
        PositionChanged?.Invoke();
    }

    private void UpdateVideo(double position)
    {
        var clip = _timeline.VideoClipAt(position);
        if (clip == _videoClip) return;
        _videoClip = clip;
        PrefetchUpcomingStills(position);

        if (clip == null)
        {
            Enqueue(() => _videoPlayer.Stop());
            ShowBlack();
            return;
        }

        if (clip.Media.IsStill)
        {
            // 圖片不交給 LibVLC：停掉影片播放器、不再接收它還在路上的影格（否則會蓋掉圖片），
            // 顯示 FFmpeg 解出的那一張。沒有「等第一格」：時鐘照常走，配樂照常播。
            Enqueue(() => _videoPlayer.Stop());
            _acceptVlcFrames = false;
            _waitingForFirstFrame = false;
            _clockBase = position;
            _clock.Restart();
            ShowStill(clip);
            return;
        }

        _acceptVlcFrames = true;
        var size = FrameExtractor.PreviewSize(clip.Media.DisplayWidth, clip.Media.DisplayHeight, MaxPreviewLongSide);
        EnsureSurface(size, clip.Media, clip.Transform);
        _clockBase = position;
        if (!clip.Reversed)
        {
            StartVideo(clip, clip.Media.Path, position, clip.SourceIn, size);
            return;
        }

        var proxySize = FrameExtractor.PreviewSize(clip.Media.DisplayWidth, clip.Media.DisplayHeight, ReverseProxyLongSide);
        var file = _proxies.GetAsync(clip.Media, clip.SourceIn, clip.SourceOut, proxySize);
        if (file.IsCompletedSuccessfully)
        {
            StartVideo(clip, file.Result, position, 0, size);
            return;
        }
        // 預覽檔還沒好：先停下時鐘與配樂，等 Tick 發現完成後再開始播。
        Enqueue(() => _videoPlayer.Stop());
        Enqueue(() => _musicPlayer.SetPause(true));
        _waitingForFirstFrame = true;
        _proxyWait = (clip, file, size);
        Status?.Invoke("正在準備倒放預覽…");
    }

    /// <summary>從 position 開始播放片段。playerBase 是播放器時間與片段內位置的差（見 _playerBase）。</summary>
    private void StartVideo(TimelineClip clip, string path, double position, double playerBase, Size2 size)
    {
        _playerBase = playerBase;
        var start = position - clip.Start + playerBase;
        var stop = clip.Duration + playerBase;
        _clockBase = position;
        _framesAtSwitch = _sink.FramesDisplayed;
        _waitingForFirstFrame = true;
        _firstFrameWait.Restart();
        Enqueue(() =>
        {
            _sink.SetTarget(size);
            PlayMedia(_videoPlayer, path, start, stop);
        });
    }

    private void UpdateMusic(double position)
    {
        var clip = _timeline.MusicClipAt(position);
        if (clip == _musicClip)
        {
            if (clip == null || _waitingForFirstFrame) return;
            var expected = clip.ToSourceTime(position) * 1000;
            var actual = _musicPlayer.Time;
            // 偏離時每個 tick 都會走到這裡；跳轉還沒執行時只更新目標，不再排新的指令（見 PendingSeek）。
            if (actual > 0 && PlaybackClock.DriftExceeded(actual, expected, MusicDriftLimitMs, PlaybackRate)
                && _musicSeek.Request((long)expected))
                Enqueue(() => _musicPlayer.Time = _musicSeek.Take());
            return;
        }

        _musicClip = clip;
        if (clip == null)
        {
            Enqueue(() => _musicPlayer.Stop());
            return;
        }

        var sourceTime = clip.ToSourceTime(position);
        var sourceOut = clip.SourceOut;
        var path = clip.Media.Path;
        Enqueue(() => PlayMedia(_musicPlayer, path, sourceTime, sourceOut, ":no-video"));
    }

    /// <summary>若 LibVLC 實際進度與時鐘差太多（如解碼跟不上），以 LibVLC 為準，避免畫面與播放頭脫鉤。</summary>
    private double FollowVideoClock(double position)
    {
        // 圖片沒有交給 LibVLC 播放，沒有進度可以對照。
        if (_videoClip == null || _videoClip.Media.IsStill) return position;
        var actual = _videoPlayer.Time;
        if (actual <= 0) return position;
        var expected = (position - _videoClip.Start + _playerBase) * 1000;
        if (!PlaybackClock.DriftExceeded(actual, expected, VideoDriftLimitMs, PlaybackRate)) return position;

        var corrected = _videoClip.Start + actual / 1000.0 - _playerBase;
        _clockBase = corrected;
        _clock.Restart();
        return corrected;
    }

    private static void ApplyVolume(MediaPlayer player, TimelineClip? clip, int rate)
    {
        if (clip == null) return;
        var volume = rate >= MuteFromRate ? 0 : VolumeCurve.ToVlcVolume(clip.Volume);
        if (player.Volume != volume) player.Volume = volume;
    }

    private void PlayMedia(MediaPlayer player, string path, double start, double stop, params string[] options)
    {
        using var media = new Media(_vlc, path);
        media.AddOption(":start-time=" + start.ToString(CultureInfo.InvariantCulture));
        media.AddOption(":stop-time=" + stop.ToString(CultureInfo.InvariantCulture));
        foreach (var option in options) media.AddOption(option);
        player.Play(media);
        // 新的媒體要重新套用倍速（在佇列上執行，讀到的是最新的倍速）。
        player.SetRate(PlaybackRate);
    }

    private void Enqueue(Action command)
    {
        _commands = _commands.ContinueWith(_ =>
        {
            // 這裡是背景佇列的最外層：任何例外都要攔下回報。逃出去的例外會讓這個 Task 進入 Faulted，
            // 沒人觀察，之後 Dispose 的 Wait 還會丟出 AggregateException，使後面的資源都不會釋放。
            try { command(); }
            catch (Exception e)
            {
                Log.Error("播放指令失敗", e);
                _dispatcher.BeginInvoke(() => Error?.Invoke($"播放失敗：{e.Message}"));
            }
        }, TaskScheduler.Default);
    }

    // ---- 倒帶 ----

    private void RewindTick()
    {
        if (!IsRewinding) return;
        var position = PlaybackClock.RewindPosition(_rewindBase, _rewindClock.Elapsed.TotalSeconds, RewindSpeed);
        if (position <= 0)
        {
            StopRewind();
            Position = 0;
            PositionChanged?.Invoke();
            ShowFrameAtPosition();
            return;
        }
        Position = position;
        PositionChanged?.Invoke();
        ShowRewindFrame();
    }

    /// <summary>顯示目前位置附近已解出的影格，並預先成批解出接下來（往回）要用的影格。</summary>
    private void ShowRewindFrame()
    {
        var clip = _timeline.VideoClipAt(Position);
        if (clip == null)
        {
            ShowBlack();
            return;
        }
        if (clip.Media.IsStill)
        {
            ShowStill(clip);
            return;
        }

        var media = clip.Media;
        var fps = media.EffectiveFrameRate;
        var frame = FrameMath.FrameIndex(clip.ToSourceTime(Position), fps);
        // 時間軸往回走時，一般片段的來源時間變小，倒放片段的來源時間變大。
        var direction = clip.Reversed ? 1 : -1;
        var step = RewindSpeed;
        var (first, last) = FrameRange(clip, fps);

        // 高倍速只解每 step 格中的一格，所以找最近的一格來顯示。
        if (RewindPlan.NearestCached(frame, direction, step, f => _frames.TryGet((media.Path, f), out var hit) ? hit : null) is { } nearest)
            ShowFrame(nearest, media, clip.Transform);

        if (_rewindFetching) return;
        if (RewindPlan.NextFetchTarget(frame, direction, step, first, last, RewindBatchFrames, f => HasFrame(media.Path, f)) is { } target)
            Observe(FetchRewindFramesAsync(media, target, direction, step, fps, first, last));
    }

    private async Task FetchRewindFramesAsync(MediaInfo media, long target, int direction, int step, double fps, long first, long last)
    {
        // FFmpeg 只能往後解，所以往回走時從前面開始解，一路解到 target。
        long start;
        int count;
        if (direction > 0)
        {
            start = target;
            count = (int)Math.Min(RewindBatchFrames, (last - target) / step + 1);
        }
        else
        {
            var back = Math.Min(RewindBatchFrames - 1, (target - first) / step);
            start = target - back * step;
            count = (int)back + 1;
        }

        _rewindFetching = true;
        try
        {
            var size = FrameExtractor.PreviewSize(media.DisplayWidth, media.DisplayHeight, MaxPreviewLongSide);
            var frames = await _extractor.ExtractRangeAsync(media.Path, start, count, step, fps, size);
            for (var i = 0; i < frames.Count; i++) _frames.Add((media.Path, start + i * step), frames[i]);
            // 來源結尾附近可能沒有影格可解，記下來，之後不再重試。
            if (frames.Count == 0) _missingFrames.AddPermanent((media.Path, target));
        }
        catch (Exception e) when (ExpectedErrors.IsProcess(e))
        {
            StopRewind();
            Error?.Invoke($"無法解出倒帶影格：{e.Message}");
        }
        finally
        {
            _rewindFetching = false;
        }
        if (IsRewinding) ShowRewindFrame();
    }

    private void PresentVlcFrame()
    {
        // 不顯示時也一定要取走影格：sink 在影格被取走前不會再通知，
        // 若在暫停、切換的瞬間直接 return，之後播放時畫面就永遠停住。
        var bitmap = _acceptVlcFrames ? _bitmap : null;
        _sink.CopyLatest((pixels, stride) =>
        {
            if (bitmap == null) return;
            // 切片段時可能還有舊尺寸的影格在路上，尺寸不符就跳過。
            if (pixels.Length != bitmap.PixelHeight * stride || stride != bitmap.PixelWidth * 4) return;
            bitmap.WritePixels(new Int32Rect(0, 0, bitmap.PixelWidth, bitmap.PixelHeight), pixels, stride, 0);
        });
    }

    /// <summary>片段在來源中的第一格與最後一格編號。</summary>
    private static (long First, long Last) FrameRange(TimelineClip clip, double fps)
    {
        return FrameMath.SourceFrameRange(clip.SourceIn, clip.SourceOut, fps);
    }

    private bool HasFrame(string path, long frame) => _frames.TryGet((path, frame), out _) || _missingFrames.Contains((path, frame));

    /// <param name="sourceStep">逐格移動時為來源影格的移動方向（+1／-1），否則為 0。</param>
    private void ShowFrameAtPosition(int sourceStep = 0)
    {
        var request = _frameQueue.NextRequestId();
        // 停在時間軸最尾端時沒有片段，改顯示最後一段的最後一格，而不是一片黑。
        var clip = _timeline.VideoClipForStill(Position);
        if (clip == null)
        {
            _frameQueue.Drop(request);
            ShowBlack();
            return;
        }

        var media = clip.Media;
        var fps = media.EffectiveFrameRate;
        var size = FrameExtractor.PreviewSize(media.DisplayWidth, media.DisplayHeight, MaxPreviewLongSide);
        var (first, last) = FrameRange(clip, fps);
        // 片段結尾的時間對到的是片段外的下一格，夾回片段內。圖片不管位置都是同一張。
        var frame = media.IsStill ? StillFrame : Math.Clamp(FrameMath.FrameIndex(clip.ToSourceTime(Position), fps), first, last);
        if (_frames.TryGet((media.Path, frame), out var cached))
        {
            _frameQueue.Drop(request);
            ShowFrame(cached, media, clip.Transform);
            if (sourceStep != 0 && !media.IsStill) PrefetchStepFrames(media, frame, sourceStep, fps, size, first, last);
            return;
        }

        // 逐格移動時，連同同方向接下來的幾格一起解，下一步就直接從快取顯示。圖片只有一張，不用。
        var batch = sourceStep == 0 || media.IsStill ? null : FrameBatch.Toward(frame, sourceStep, first, last, StepBatchFrames);
        // 背景正在預先解下一批時會被中止：一次只跑一個 FFmpeg，不中止的話要等那一批解完才輪到這一格。
        if (_frameQueue.Submit(new FrameRequest(media, clip.Transform, size, fps, frame, request, batch)))
            Observe(ExtractPendingFramesAsync());
    }

    /// <summary>逐格移動中，快取快用完時先在背景解下一批；正在解別的影格時不插隊。</summary>
    private void PrefetchStepFrames(MediaInfo media, long frame, int sourceStep, double fps, Size2 size, long first, long last)
    {
        if (_frameQueue.Running || _frameQueue.HasPending) return;
        if (FrameBatch.FirstMissing(frame, sourceStep, first, last, StepPrefetchLead, f => HasFrame(media.Path, f)) is not { } missing) return;
        if (_frameQueue.TrySubmitPrefetch(new FrameRequest(media, FrameTransform.Identity, size, fps, missing, 0,
                FrameBatch.Toward(missing, sourceStep, first, last, StepBatchFrames), Show: false)))
            Observe(ExtractPendingFramesAsync());
    }

    /// <summary>
    /// 背景工作不等結果。預料之外的錯誤若不處理就會被默默吞掉，使用者只看到畫面不更新；
    /// 在這裡轉成錯誤訊息。已知的錯誤（FFmpeg 失敗等）各工作自己處理，不會走到這裡。
    /// </summary>
    private void Observe(Task task) =>
        task.ContinueWith(t => _dispatcher.BeginInvoke(() => Error?.Invoke($"預覽發生錯誤：{t.Exception!.GetBaseException().Message}")),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    /// <summary>一次只跑一個 FFmpeg，並只保留最新的請求，拖曳時才不會排隊落後。</summary>
    private async Task ExtractPendingFramesAsync()
    {
        _frameQueue.StartRun();
        try
        {
            while (_frameQueue.TryTake(out var request))
            {
                var key = (request.Media.Path, request.Frame);
                // 前一批（例如逐格預先解碼）可能已經解出這一格。
                RawFrame? frame;
                if (_frames.TryGet(key, out var cached)) frame = cached;
                else
                {
                    // 只有背景預先解碼可以被中止；要顯示的畫面一定解完。
                    var token = _frameQueue.BeginExtract(interruptible: !request.Show);
                    try
                    {
                        frame = await ExtractRequestAsync(request, token);
                    }
                    catch (OperationCanceledException)
                    {
                        continue; // 被要顯示的畫面插隊，這一批之後需要時再解
                    }
                    catch (Exception e) when (ExpectedErrors.IsProcess(e))
                    {
                        // 這一格解不出來：回報後繼續處理期間排進來的請求。
                        // 在這裡結束迴圈的話，排進來的請求會留在佇列裡沒人處理，畫面要等下次移動播放頭才更新。
                        Error?.Invoke($"無法解出預覽影格：{e.Message}");
                        // 記下背景預先解碼失敗的那一格，否則逐格移動時會一再重試同一批。
                        if (!request.Show) _missingFrames.Add(key);
                        continue;
                    }
                    finally
                    {
                        _frameQueue.EndExtract();
                    }
                }
                if (frame == null)
                {
                    if (!request.Show) _missingFrames.AddPermanent(key);
                    continue;
                }
                // 拖曳中也顯示解好的影格，畫面才會跟著動；但不可蓋掉較新的畫面（如空白處的黑畫面）。
                if (!_frameQueue.ShouldShow(request.Request, request.Show, IsPlaying, IsRewinding)) continue;
                _frameQueue.MarkShown(request.Request);
                ShowFrame(frame, request.Media, request.Transform);
            }
        }
        finally
        {
            _frameQueue.EndRun();
        }
    }

    /// <summary>解出請求的影格並放進快取；有 Batch 時一次解整批。</summary>
    private async Task<RawFrame?> ExtractRequestAsync(FrameRequest request, CancellationToken token)
    {
        var path = request.Media.Path;
        if (request.Media.IsStill)
        {
            // 圖片不能加 -ss（JPEG 會解不出畫面，見 FrameExtractor）。
            var still = await _extractor.ExtractAsync(path, 0, request.Size, token, still: true);
            if (still != null) _frames.Add((path, StillFrame), still);
            return still;
        }
        if (request.Batch is { } batch)
        {
            var frames = await _extractor.ExtractRangeAsync(path, batch.Start, batch.Count, 1, request.Fps, request.Size, token);
            for (var i = 0; i < frames.Count; i++) _frames.Add((path, batch.Start + i), frames[i]);
            if (_frames.TryGet((path, request.Frame), out var fromBatch)) return fromBatch;
        }

        var seek = FrameMath.FrameSeekTime(request.Frame, request.Fps);
        var frame = await _extractor.ExtractAsync(path, seek, request.Size, token)
            // 來源結尾附近可能定位不到影格，退回前一小段。
            ?? await _extractor.ExtractAsync(path, Math.Max(0, seek - 0.25), request.Size, token);
        if (frame != null) _frames.Add((path, request.Frame), frame);
        return frame;
    }

    /// <summary>
    /// 播放或倒帶經過圖片片段時顯示那張圖：已經解好就直接顯示，否則在背景解出（見 <see cref="LoadStillAsync"/>）。
    /// 暫停與拖曳走 <see cref="ShowFrameAtPosition"/>；那條路的影格佇列在播放與倒帶時不顯示解好的畫面，所以這裡另外處理。
    /// </summary>
    private void ShowStill(TimelineClip clip)
    {
        var media = clip.Media;
        if (_frames.TryGet((media.Path, StillFrame), out var cached))
        {
            ShowFrame(cached, media, clip.Transform);
            return;
        }
        if (_stillsLoading.Add(media.Path)) Observe(LoadStillAsync(media));
    }

    /// <summary>
    /// 播放中先在背景解出接下來的圖片（最多 <see cref="StillLookahead"/> 張、一次一張），播到時就能馬上顯示，
    /// 不會先停在上一段影片的最後一格。只看前面幾張：影格快取只有 <see cref="FrameCacheCapacity"/> 格，
    /// 全部先解會把拖曳用的影格擠掉，照片多時也會同時開一堆 FFmpeg。
    /// </summary>
    private void PrefetchUpcomingStills(double position)
    {
        var upcoming = _timeline.VideoClips.Where(c => c.Media.IsStill && c.End > position).Select(c => c.Media)
            .DistinctBy(m => m.Path, StringComparer.OrdinalIgnoreCase).Take(StillLookahead)
            // 解不出來的圖片（記在 _missingFrames）不重試，否則解完一張就接著再試同一張，一直重複。
            .Where(m => !HasFrame(m.Path, StillFrame) && !_stillsLoading.Contains(m.Path)).ToList();
        if (upcoming.Count == 0 || _stillsLoading.Count > 0) return;
        // 一次只解一張：解完這張後，下一次換片段（UpdateVideo）時再看下一張。
        _stillsLoading.Add(upcoming[0].Path);
        Observe(LoadStillAsync(upcoming[0]));
    }

    /// <summary>播放或倒帶中，畫面上應該是哪個片段；暫停時為 null（暫停時的畫面由 ShowFrameAtPosition 負責）。</summary>
    private TimelineClip? PlayingClip() =>
        IsPlaying ? _videoClip : IsRewinding ? _timeline.VideoClipAt(Position) : null;

    /// <summary>
    /// 在背景解出圖片並放進快取。解好時若播放或倒帶正停在用這張圖的片段上，就顯示出來：
    /// 看的是「現在的片段用不用這張圖」，不是開始解的那個片段。同一張圖分割成兩段時，
    /// 解好前可能已經播到第二段，而第二段因為這張圖已在解而沒有另外啟動。
    /// </summary>
    private async Task LoadStillAsync(MediaInfo media)
    {
        try
        {
            var size = FrameExtractor.PreviewSize(media.DisplayWidth, media.DisplayHeight, MaxPreviewLongSide);
            var frame = await _extractor.ExtractAsync(media.Path, 0, size, still: true);
            if (frame == null)
            {
                _missingFrames.Add((media.Path, StillFrame));
                Error?.Invoke($"無法解出圖片：{media.FileName}");
                return;
            }
            _frames.Add((media.Path, StillFrame), frame);
            if (PlayingClip() is { } current && current.Media.Path == media.Path)
                ShowFrame(frame, current.Media, current.Transform);
        }
        catch (Exception e) when (ExpectedErrors.IsProcess(e))
        {
            _missingFrames.Add((media.Path, StillFrame));
            Error?.Invoke($"無法解出圖片：{e.Message}");
        }
        finally
        {
            _stillsLoading.Remove(media.Path);
        }
        // 接著解下一張（播放中才需要）。
        if (IsPlaying) PrefetchUpcomingStills(Position);
    }

    private void ShowFrame(RawFrame frame, MediaInfo media, FrameTransform transform)
    {
        EnsureSurface(new Size2(frame.Width, frame.Height), media, transform);
        _bitmap!.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Bgra, frame.Width * 4, 0);
    }

    private void EnsureSurface(Size2 size, MediaInfo media, FrameTransform transform)
    {
        var changed = _surfaceMedia != media || _surfaceTransform != transform;
        if (_bitmap == null || _bitmap.PixelWidth != size.Width || _bitmap.PixelHeight != size.Height)
        {
            _bitmap = new WriteableBitmap(size.Width, size.Height, 96, 96, PixelFormats.Bgr32, null);
            changed = true;
        }
        _surfaceMedia = media;
        _surfaceTransform = transform;
        if (changed) SurfaceChanged?.Invoke(_bitmap, media, transform);
    }

    private void ShowBlack()
    {
        if (_bitmap == null && _surfaceMedia == null) return;
        _bitmap = null;
        _surfaceMedia = null;
        SurfaceChanged?.Invoke(null, null, FrameTransform.Identity);
    }

    public void Dispose()
    {
        Stop();
        _timer.Stop();
        _rewindTimer.Stop();
        // 等背景佇列做完再釋放播放器。逾時代表某個 LibVLC 呼叫卡住：此時釋放播放器會與它同時進行，
        // 所以略過原生資源（程式即將結束，由作業系統回收），只清掉暫存檔。
        // Enqueue 會攔下每個指令的例外，佇列的 Task 不會進入 Faulted，所以這裡的 Wait 不會丟出例外。
        if (_commands.Wait(TimeSpan.FromSeconds(2)))
        {
            _videoPlayer.Dispose();
            _musicPlayer.Dispose();
            _vlc.Dispose();
            _sink.Dispose();
        }
        _proxies.Dispose();
    }
}
