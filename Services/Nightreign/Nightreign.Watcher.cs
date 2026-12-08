using System.Collections.Concurrent;
using System.Runtime.Versioning;

using Alexander.Shared;

namespace Alexander.Services.Nightreign;

// What the commands and the tab use.
public interface IGameEvents {
	IGameEventStore Store { get; }

	// What the watching Shell last said; null when none is watching.
	GameEventsStatus? Status();

	// Hands a request (label / ask / calibrate) to the watching Shell and
	// waits for its answer.
	Task<(bool Ok, string Message)> RequestAsync(string kind, string eventName, bool answer, TimeSpan timeout, CancellationToken cancellationToken);
}

// Watches the game for its events.
//
// One thread, while watching is on and the game's window is in front:
//   - squares, spread evenly over the window, are read from the screen in
//     turn (each one again every "Each square updates"), and kept as small
//     signatures;
//   - every few seconds each event is checked: when its squares look like a
//     remembered answer, that answer is reused - nothing is sent anywhere.
//     Otherwise, if asking is on, the squares go to the judge (the AI) as
//     one picture with the event's question; its yes or no is remembered;
//   - when an answer changes, it's reported and the event's command runs.
// Before any question the usage guard is asked: with the AI budget, the
// day's limit or the Claude app's usage nearly used up, nothing is sent.
// Only one Shell watches at a time (a named mutex); the others see what it
// does through shared memory and hand it requests through the config file.
//
// Off is off: while watching is off there is no thread, no timer, no
// capture and nothing open on the graphics card - the module does nothing
// at all until /game start (or the tab's Start). Turning it off, from any
// Shell, ends the thread within a second.
[SupportedOSPlatform("windows")]
public sealed class GameEventWatcher(
	IGameEventStore store,
	IGameScreen screen,
	IEventJudge judge,
	IUsageGuard usage,
	ISquareRecorder recorder,
	IOutputWriter output,
	IAppLog log) : IGameEvents, IDisposable {

	private const string OwnerName = @"Local\Alexander.Nightreign.Events.Owner";

	private sealed class Square {
		public PixelRect Rect;
		public byte[]? Signature;
		public long ReadFrame = -1;
		public long NextDue;
	}

	private sealed class EventRun {
		public bool? State;
		public DateTime? Since;
		public string? Source;
		public long NextCheck;
		public bool Asking;
		public List<GameEventSample> Samples = [];
	}

	private readonly SharedBlock<GameEventsStatus> shared = new("Events.Status");
	private readonly CancellationTokenSource stop = new();
	private readonly ConcurrentQueue<Action> finished = new();
	private readonly object startGate = new();
	private Thread? thread;

	// Everything below belongs to the watching thread.
	private GameEventConfig config = new();
	private DateTime configStamp = DateTime.MaxValue;
	private SquareOptions options = SquareSettings.Read();
	private GameWindow window;
	private ISquareCapture? capture;
	private readonly List<Square> squares = [];
	private readonly Dictionary<string, int[]> byGrid = new(StringComparer.Ordinal);
	private readonly Dictionary<string, EventRun> runs = new(StringComparer.OrdinalIgnoreCase);
	private string layoutKey = "";
	private int side;
	private string phase = "off";
	private string? error;
	private long nextOptions, nextWindow, retryAt, nextPublish, askPausedUntil;
	private long reads;
	private string? handledRequest, requestId, requestMessage;
	private bool requestOk;
	private string? stopReason;
	private long stopCheckedAt = long.MinValue;

	// Recording: the squares read since the last frame, each with where it
	// lies on the window, handed to the recorder once a period (it writes
	// them to disk; the video is made later, by the encoder).
	private List<RecordedSquare> updates = [];
	private int recordWidth, recordHeight;
	private string recordKey = "";
	private bool recording;
	private long nextFrameAt, recordRetryAt, recordedFrames;
	private string? recordProblem;

	public IGameEventStore Store => store;

	// Starts the thread, unless it's running. It ends by itself when
	// watching is turned off.
	public void EnsureStarted() {
		lock (startGate) {
			if (thread is not null || stop.IsCancellationRequested) {
				return;
			}

			thread = new Thread(Run) { IsBackground = true, Name = "Nightreign events" };
			thread.Start();
		}
	}

	public GameEventsStatus? Status() {
		var status = shared.Read();
		return status is null || DateTime.UtcNow - status.At > TimeSpan.FromSeconds(8) ? null : status;
	}

	public async Task<(bool Ok, string Message)> RequestAsync(
		string kind, string eventName, bool answer, TimeSpan timeout, CancellationToken cancellationToken) {

		var id = Guid.NewGuid().ToString("N");

		store.Update(saved => saved.Request = new GameEventRequest {
			Id = id,
			Kind = kind,
			Event = eventName,
			Answer = answer,
			At = DateTime.UtcNow
		});

		var until = DateTime.UtcNow + timeout;

		while (DateTime.UtcNow < until) {
			await Task.Delay(200, cancellationToken);

			if (Status() is { } status && status.RequestId == id) {
				return (status.RequestOk, status.RequestMessage ?? "");
			}
		}

		return (false, "No answer from the watcher - is it on (/game start)?");
	}

	public void Dispose() {
		stop.Cancel();
		thread?.Join(4000);
		shared.Dispose();
	}

	// --- the thread ------------------------------------------------------------------

	private void Run() {
		screen.PrepareThread();

		using var owner = new Mutex(false, OwnerName);
		var owned = false;

		try {
			while (!stop.IsCancellationRequested) {
				try {
					ReloadConfig();

					// Turned off: let everything go and end (the finally below).
					if (!config.Enabled) {
						break;
					}

					if (!owned) {
						try {
							owned = owner.WaitOne(0);
						}
						catch (AbandonedMutexException) {
							owned = true;
						}

						if (!owned) {
							Wait(2000);
							continue;
						}
					}

					Wait(Step());
				}
				catch (Exception exception) when (exception is not OperationCanceledException) {
					CloseCapture();
					phase = "error";
					error = exception.Message;
					log.WriteLine($"[game] {exception}");
					Publish(force: true);
					Wait(3000);
				}
			}
		}
		finally {
			CloseCapture();

			if (owned) {
				try {
					phase = "off";
					Publish(force: true);
				}
				catch (Exception) {
					// Shutting down.
				}

				owner.ReleaseMutex();
			}

			lock (startGate) {
				thread = null;
			}
		}

		// Turned on again just as it was ending.
		if (!stop.IsCancellationRequested && store.Load().Enabled) {
			EnsureStarted();
		}
	}

	private void Wait(int milliseconds) {
		stop.Token.WaitHandle.WaitOne(milliseconds);
	}

	private void ReloadConfig() {
		var stamp = store.Stamp();

		if (stamp == configStamp) {
			return;
		}

		configStamp = stamp;
		config = store.Load();
	}

	// One turn; returns how long to sleep.
	private int Step() {
		var now = Environment.TickCount64;

		while (finished.TryDequeue(out var done)) {
			done();
		}

		if (now >= nextOptions) {
			options = SquareSettings.Read(config.Process);
			nextOptions = now + 500;
		}

		if (now >= nextWindow) {
			window = screen.Find(config.Process);
			nextWindow = now + 250;
		}

		if (!window.InFront) {
			CloseCapture();
			phase = window.Running ? "background" : "waiting";
			error = null;

			if (PendingRequest() is { } waiting) {
				handledRequest = waiting.Id;
				Finish(waiting.Id, false, "Nightreign isn't in front - switch to it before the countdown ends.");
			}

			Publish();
			return 500;
		}

		Layout();

		if (capture is null) {
			if (now < retryAt) {
				Publish();
				return 500;
			}

			try {
				capture = screen.Open(window.Client);
				capture.SetRegions([.. squares.Select(square => square.Rect)]);
				error = null;
			}
			catch (CaptureException exception) {
				CloseCapture();
				phase = "error";
				error = exception.Message;
				retryAt = now + 3000;
				Publish();
				return 500;
			}
		}

		phase = "watching";

		try {
			HandleRequest();
			ReadDue(now);
			CheckEvents(now);
			Record(now);
		}
		catch (CaptureException exception) {
			// The screen changed under it (resolution, a full-screen switch,
			// the lock screen): start over shortly.
			CloseCapture();
			phase = "error";
			error = exception.Message;
			retryAt = now + 1000;
		}

		Publish();

		var next = squares.Count == 0 ? 250 : squares.Min(square => square.NextDue) - Environment.TickCount64;

		if (recording) {
			next = Math.Min(next, nextFrameAt - Environment.TickCount64);
		}

		return (int)Math.Clamp(next, 5, 250);
	}

	private void CloseCapture() {
		StopRecording();
		capture?.Dispose();
		capture = null;

		foreach (var square in squares) {
			square.ReadFrame = -1;
		}
	}

	// The squares to take: the most (the setting) for the tab, and each
	// event's own grid. A square two grids share is taken once.
	private void Layout() {
		var grids = new List<string> { options.Grid };

		foreach (var gameEvent in config.Events.Where(found => found.Enabled)) {
			var grid = GridOf(gameEvent);

			if (!grids.Contains(grid)) {
				grids.Add(grid);
			}
		}

		var key = $"{window.Client}|{options.Size}|{options.PeriodMs}|{string.Join(',', grids)}";

		if (key == layoutKey) {
			return;
		}

		layoutKey = key;
		side = Math.Max(4, Math.Min(options.Size, Math.Min(window.Client.Width, window.Client.Height)));
		squares.Clear();
		byGrid.Clear();

		var known = new Dictionary<PixelRect, int>();

		foreach (var grid in grids) {
			var rects = RectsOf(grid);
			var indices = new int[rects.Count];

			for (var cell = 0; cell < rects.Count; cell++) {
				if (!known.TryGetValue(rects[cell], out var index)) {
					index = squares.Count;
					known[rects[cell]] = index;
					squares.Add(new Square { Rect = rects[cell] });
				}

				indices[cell] = index;
			}

			byGrid[grid] = indices;
		}

		// The squares take turns: spread over one period.
		var now = Environment.TickCount64;

		for (var index = 0; index < squares.Count; index++) {
			squares[index].NextDue = now + (long)index * options.PeriodMs / squares.Count;
		}

		capture?.SetRegions([.. squares.Select(square => square.Rect)]);
	}

	private string GridOf(GameEvent gameEvent) {
		return gameEvent.Grid is { } grid && SquareSettings.Grids.Contains(grid) ? grid : options.Grid;
	}

	// A grid's squares over the game's window, left to right, top to bottom.
	private List<PixelRect> RectsOf(string grid) {
		var (columns, rows) = SquareSettings.ParseGrid(grid);
		var client = window.Client;
		var rects = new List<PixelRect>(columns * rows);

		for (var row = 0; row < rows; row++) {
			for (var column = 0; column < columns; column++) {
				var centerX = (column + 0.5) / columns * client.Width;
				var centerY = (row + 0.5) / rows * client.Height;

				rects.Add(new PixelRect(
					client.X + (int)Math.Round(centerX - side / 2.0),
					client.Y + (int)Math.Round(centerY - side / 2.0),
					side,
					side));
			}
		}

		return rects;
	}

	// The squares whose turn it is: one frame from the screen (if it
	// changed), then only they are read back.
	private void ReadDue(long now) {
		var due = new List<int>();

		for (var index = 0; index < squares.Count; index++) {
			if (squares[index].NextDue <= now) {
				due.Add(index);
			}
		}

		if (due.Count == 0 || capture is null) {
			return;
		}

		capture.Refresh();

		if (capture.HasContent) {
			// A square already read from this very frame is as it was.
			var frame = capture.Frames;
			var stale = due.Where(index => squares[index].ReadFrame != frame).ToList();

			capture.Read(stale, (index, rgb) => {
				var square = squares[index];
				square.Signature = SquareSignature.Of(rgb, square.Rect.Width, square.Rect.Height);
				square.ReadFrame = frame;
				reads++;
				Draw(square.Rect, rgb);
			});
		}

		foreach (var index in due) {
			var square = squares[index];
			square.NextDue += options.PeriodMs;

			if (square.NextDue <= now) {
				square.NextDue = now + options.PeriodMs;
			}
		}
	}

	// --- recording ---------------------------------------------------------------------

	// A square just read, kept for the next frame with where it lies on the
	// window (nothing is drawn or encoded here: the recorder writes the squares
	// to disk, and the encoder makes the video later).
	private void Draw(PixelRect rect, byte[] rgb) {
		if (recording) {
			updates.Add(new RecordedSquare(rect.X - window.Client.X, rect.Y - window.Client.Y, rect.Width, rect.Height, rgb));
		}
	}

	// While recording is on: one frame a period, the squares as last read.
	// A change of the window's size or of how often starts a new recording.
	private void Record(long now) {
		if (!config.Record) {
			StopRecording();
			recordProblem = null;
			return;
		}

		var key = $"{window.Client.Width}x{window.Client.Height}|{options.PeriodMs}|{config.RecordFolder}|{config.Encoder}";

		if (!recording || key != recordKey) {
			if (key == recordKey && now < recordRetryAt) {
				return;
			}

			StopRecording();
			recordKey = key;

			// A video's sides are even.
			recordWidth = window.Client.Width / 2 * 2;
			recordHeight = window.Client.Height / 2 * 2;

			recording = recordWidth >= 2 && recordHeight >= 2 && recorder.Start(new RecordingFormat(
				config.Process, recordWidth, recordHeight, 1000.0 / options.PeriodMs, config.RecordFolder));

			if (!recording) {
				var why = recorder.Problem ?? "The recording couldn't be started.";

				if (why != recordProblem) {
					Report(why);
				}

				recordProblem = why;
				recordRetryAt = now + 60_000;
				return;
			}

			recordProblem = null;
			updates = [];
			nextFrameAt = now + options.PeriodMs;
			Report($"Recording to {recorder.Folder} - the video is made later, when {config.Process} isn't open.");

			// Every square is drawn afresh into the new frame.
			foreach (var square in squares) {
				square.ReadFrame = -1;
			}

			return;
		}

		// It ended by itself (ffmpeg gone, the disk full).
		if (recorder.Problem is { } problem) {
			StopRecording();
			recordProblem = problem;
			recordRetryAt = now + 60_000;
			Report(problem);
			return;
		}

		if (now >= nextFrameAt) {
			var frame = updates;
			updates = [];
			recorder.Frame(frame);
			recordedFrames++;
			nextFrameAt += options.PeriodMs;

			if (nextFrameAt <= now) {
				nextFrameAt = now + options.PeriodMs;
			}
		}
	}

	private void StopRecording() {
		if (recording) {
			var folder = recorder.Folder;
			recorder.Stop();
			Report($"Recording ended: {folder}");
		}

		recording = false;
		updates = [];
	}

	private EventRun RunOf(GameEvent gameEvent) {
		if (!runs.TryGetValue(gameEvent.Name, out var run)) {
			run = new EventRun { Samples = store.LoadSamples(gameEvent.Name) };
			runs[gameEvent.Name] = run;
		}

		return run;
	}

	private void CheckEvents(long now) {
		foreach (var gameEvent in config.Events) {
			if (!gameEvent.Enabled) {
				continue;
			}

			var run = RunOf(gameEvent);

			if (now < run.NextCheck) {
				continue;
			}

			var grid = GridOf(gameEvent);
			var signature = SignatureOf(grid);

			if (signature is null) {
				// Not every square has had its turn yet.
				run.NextCheck = now + 200;
				continue;
			}

			run.NextCheck = now + Math.Max(1, gameEvent.Every) * 1000L;

			if (Remembered(run, grid, signature) is { } answer) {
				Apply(gameEvent, run, answer, "remembered");
			} else if (config.Ai && !run.Asking && now >= askPausedUntil) {
				if (WhyStop() is { } why) {
					askPausedUntil = now + 5 * 60 * 1000;
					Report($"The AI isn't asked for now: {why}. Only remembered answers until that changes (checked again in 5 minutes).");
				} else if (store.AsksToday() >= config.MaxAsksPerDay) {
					askPausedUntil = now + 10 * 60 * 1000;
					Report($"The AI has been asked {config.MaxAsksPerDay} times today (the most allowed: /game ai --max). Only remembered answers from here.");
				} else {
					Ask(gameEvent, run, grid, then: null);
				}
			}
		}
	}

	// Why the AI shouldn't be asked now (the usage is about to run out), or
	// null. Looked up at most every 20 s.
	private string? WhyStop() {
		var now = Environment.TickCount64;

		if (stopCheckedAt == long.MinValue || now - stopCheckedAt > 20_000) {
			stopCheckedAt = now;
			stopReason = usage.WhyStop(config.StopAtPercent);
		}

		return stopReason;
	}

	// A grid's signatures end to end; null while a square hasn't been read.
	private byte[]? SignatureOf(string grid) {
		if (!byGrid.TryGetValue(grid, out var indices)) {
			return null;
		}

		var all = new byte[indices.Length * SquareSignature.Length];

		for (var cell = 0; cell < indices.Length; cell++) {
			if (squares[indices[cell]].Signature is not { } signature) {
				return null;
			}

			signature.CopyTo(all, cell * SquareSignature.Length);
		}

		return all;
	}

	// The answer of the remembered moment that looks most like this one, if
	// one is close enough.
	private bool? Remembered(EventRun run, string grid, byte[] signature) {
		GameEventSample? nearest = null;
		var least = double.MaxValue;

		foreach (var sample in run.Samples) {
			if (sample.Grid != grid || sample.Size != side) {
				continue;
			}

			var distance = SquareSignature.Distance(sample.Bytes, signature);

			if (distance < least) {
				least = distance;
				nearest = sample;
			}
		}

		return nearest is not null && least <= options.Tolerance ? nearest.Answer : null;
	}

	// The grid's squares as they are right now, in full.
	private SquareBundle? Snapshot(string grid) {
		if (capture is null || !byGrid.TryGetValue(grid, out var indices)) {
			return null;
		}

		capture.Refresh();

		if (!capture.HasContent) {
			return null;
		}

		var pixels = new Dictionary<int, byte[]>();
		var frame = capture.Frames;

		capture.Read(indices.Distinct().ToList(), (index, rgb) => {
			pixels[index] = rgb;
			squares[index].Signature = SquareSignature.Of(rgb, side, side);
			squares[index].ReadFrame = frame;
			reads++;
			Draw(squares[index].Rect, rgb);
		});

		return indices.All(pixels.ContainsKey)
			? new SquareBundle(grid, side, [.. indices.Select(index => pixels[index])])
			: null;
	}

	private void Remember(GameEvent gameEvent, EventRun run, SquareBundle bundle, bool answer, string source) {
		run.Samples.Add(new GameEventSample {
			Grid = bundle.Grid,
			Size = bundle.Side,
			Answer = answer,
			Source = source,
			At = DateTime.Now,
			Data = Convert.ToBase64String(bundle.Signature())
		});

		store.SaveSamples(gameEvent.Name, run.Samples);
	}

	// Sends the squares to the judge; the answer comes back on this thread.
	private void Ask(GameEvent gameEvent, EventRun run, string grid, Action<JudgeReply>? then) {
		var bundle = Snapshot(grid);

		if (bundle is null) {
			then?.Invoke(new JudgeReply(null, "The squares haven't been read yet."));
			return;
		}

		run.Asking = true;
		store.CountAsk();

		var client = config.Client;
		var token = stop.Token;

		_ = Task.Run(async () => {
			JudgeReply reply;
			var failed = false;

			try {
				reply = await judge.AskAsync(gameEvent.Question, bundle, client, token);
			}
			catch (OperationCanceledException) {
				return;
			}
			catch (Exception exception) {
				reply = new JudgeReply(null, exception.Message);
				failed = true;
			}

			finished.Enqueue(() => {
				run.Asking = false;

				if (reply.Answer is { } answer) {
					Remember(gameEvent, run, bundle, answer, "ai");
					Apply(gameEvent, run, answer, "AI");
				} else if (then is null) {
					// Asked by itself and got nothing: not again for a while.
					askPausedUntil = Environment.TickCount64 + (failed ? 5 : 1) * 60 * 1000;
					Report(failed
						? $"{gameEvent.Name}: the AI couldn't be asked ({reply.Text}). Trying again in 5 minutes."
						: $"{gameEvent.Name}: the AI answered neither yes nor no (\"{Short(reply.Text)}\").");
				}

				then?.Invoke(reply);
			});
		}, token);
	}

	private void Apply(GameEvent gameEvent, EventRun run, bool answer, string source) {
		run.Source = source;

		if (run.State == answer) {
			return;
		}

		var first = run.State is null;
		run.State = answer;
		run.Since = DateTime.Now;

		// "Not happening" as the first thing known isn't news.
		if (first && !answer) {
			return;
		}

		Report($"{gameEvent.Name}: {(answer ? "yes" : "no")} ({source})");
		store.LogEvent($"{gameEvent.Name} {(answer ? "yes" : "no")} {source}");

		var command = answer ? gameEvent.OnYes : gameEvent.OnNo;

		if (!string.IsNullOrWhiteSpace(command)) {
			RunCommand(gameEvent.Name, command);
		}
	}

	private void RunCommand(string name, string command) {
		var token = stop.Token;

		_ = Task.Run(async () => {
			try {
				var result = await ShellCommandRunner.RunShellCommandAsync(
					command,
					Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
					line => log.WriteLine($"[game] {name}: {line}"),
					line => log.WriteLine($"[game] {name}: ERROR: {line}"),
					token);

				Report($"{name}: ran its command (exit {result.ExitCode}).");
			}
			catch (OperationCanceledException) {
				// Stopped.
			}
			catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception) {
				Report($"{name}: its command failed to run: {exception.Message}");
			}
		}, token);
	}

	// --- requests ----------------------------------------------------------------------

	private GameEventRequest? PendingRequest() {
		return config.Request is { } request
			&& request.Id != handledRequest
			&& DateTime.UtcNow - request.At < TimeSpan.FromSeconds(90)
				? request
				: null;
	}

	private void HandleRequest() {
		if (PendingRequest() is not { } request) {
			return;
		}

		var id = request.Id;
		handledRequest = id;

		if (config.Find(request.Event) is not { } gameEvent) {
			Finish(id, false, $"No event named '{request.Event}'.");
			return;
		}

		var run = RunOf(gameEvent);
		var grid = GridOf(gameEvent);

		switch (request.Kind) {
			case "label":
				if (Snapshot(grid) is not { } bundle) {
					Finish(id, false, "The squares couldn't be read.");
					return;
				}

				Remember(gameEvent, run, bundle, request.Answer, "you");
				Apply(gameEvent, run, request.Answer, "you");

				Finish(id, true,
					$"Remembered: {gameEvent.Name} = {(request.Answer ? "yes" : "no")} on {bundle.Squares.Count} squares " +
					$"({run.Samples.Count(sample => sample.Answer)} yes, {run.Samples.Count(sample => !sample.Answer)} no remembered).");
				break;

			case "ask":
				if (run.Asking) {
					Finish(id, false, "It's being asked already.");
					return;
				}

				if (WhyStop() is { } stopped) {
					Finish(id, false, $"Not asked: {stopped}.");
					return;
				}

				Ask(gameEvent, run, grid, reply => Finish(id, reply.Answer is not null,
					reply.Answer is { } answer
						? $"{gameEvent.Name}: {(answer ? "yes" : "no")} (AI, on {SquareSettings.CountOf(grid)} squares; {reply.Usage})"
						: $"{gameEvent.Name}: no yes-or-no answer (\"{Short(reply.Text)}\")."));
				break;

			case "calibrate":
				if (WhyStop() is { } halted) {
					Finish(id, false, $"Not calibrated: {halted}.");
					return;
				}

				Calibrate(gameEvent, run, id);
				break;

			default:
				Finish(id, false, $"Unknown request '{request.Kind}'.");
				break;
		}
	}

	// Fewest squares that still get the answer the most squares get: every
	// level is taken from the same frame, then the judge is asked from the
	// most down, stopping at the first level it answers differently.
	private void Calibrate(GameEvent gameEvent, EventRun run, string id) {
		if (capture is null) {
			Finish(id, false, "The squares couldn't be read.");
			return;
		}

		var levels = SquareSettings.LevelsUpTo(options.Grid);
		var all = new List<PixelRect>();
		var ranges = new List<(string Grid, int Start, int Count)>();

		foreach (var level in levels) {
			var rects = RectsOf(level);
			ranges.Add((level, all.Count, rects.Count));
			all.AddRange(rects);
		}

		var pixels = new Dictionary<int, byte[]>();

		try {
			capture.SetRegions(all);

			for (var attempt = 0; attempt < 20 && !capture.HasContent; attempt++) {
				capture.Refresh();

				if (!capture.HasContent) {
					Wait(50);
				}
			}

			capture.Read([.. Enumerable.Range(0, all.Count)], (index, rgb) => pixels[index] = rgb);
		}
		catch (CaptureException exception) {
			Finish(id, false, exception.Message);
			throw;
		}

		// Back to the usual squares.
		capture.SetRegions([.. squares.Select(square => square.Rect)]);

		foreach (var square in squares) {
			square.ReadFrame = -1;
		}

		if (pixels.Count != all.Count) {
			Finish(id, false, "The squares couldn't be read.");
			return;
		}

		// Most squares first.
		var bundles = ranges
			.Select(range => new SquareBundle(range.Grid, side, [.. Enumerable.Range(range.Start, range.Count).Select(index => pixels[index])]))
			.Reverse()
			.ToList();

		run.Asking = true;

		var client = config.Client;
		var most = config.MaxAsksPerDay;
		var stopAt = config.StopAtPercent;
		var token = stop.Token;

		_ = Task.Run(async () => {
			var asked = new List<(SquareBundle Bundle, bool Answer)>();
			bool? reference = null;
			var chosen = bundles[0].Grid;
			string? problem = null;

			try {
				foreach (var bundle in bundles) {
					if (store.AsksToday() >= most) {
						problem = $"Stopped: the AI has been asked {most} times today.";
						break;
					}

					if (usage.WhyStop(stopAt) is { } why) {
						problem = $"Stopped: {why}.";
						break;
					}

					store.CountAsk();
					var reply = await judge.AskAsync(gameEvent.Question, bundle, client, token);

					if (reply.Answer is not { } answer) {
						problem = $"The AI answered neither yes nor no on {bundle.Squares.Count} squares (\"{Short(reply.Text)}\").";
						break;
					}

					asked.Add((bundle, answer));

					if (reference is null) {
						reference = answer;
					} else if (answer != reference) {
						break;
					}

					chosen = bundle.Grid;
				}
			}
			catch (OperationCanceledException) {
				return;
			}
			catch (Exception exception) {
				problem = $"The AI couldn't be asked: {exception.Message}";
			}

			finished.Enqueue(() => {
				run.Asking = false;

				foreach (var (bundle, answer) in asked) {
					Remember(gameEvent, run, bundle, answer, "ai");
				}

				if (reference is not { } said) {
					Finish(id, false, problem ?? "The AI wasn't asked.");
					return;
				}

				store.Update(saved => {
					if (saved.Find(gameEvent.Name) is { } found) {
						found.Grid = chosen;
					}
				});

				Finish(id, true,
					$"{gameEvent.Name}: the AI said {(said ? "yes" : "no")} on {bundles[0].Squares.Count} squares, " +
					$"and still on {SquareSettings.CountOf(chosen)} - it's judged on {SquareSettings.CountOf(chosen)} ({chosen}) from now on. " +
					$"{asked.Count} AI request{(asked.Count == 1 ? "" : "s")}." +
					(said ? "" : " It said no throughout: calibrate while it's happening for this to mean much.") +
					(problem is null ? "" : " " + problem));
			});
		}, token);
	}

	// The answer to a request, for the Shell that made it.
	private void Finish(string id, bool ok, string message) {
		requestId = id;
		requestOk = ok;
		requestMessage = message;

		screen.Signal(ok);
		Publish(force: true);
	}

	// --- telling ---------------------------------------------------------------------

	private void Report(string message) {
		var line = $"[game] {message}";

		try {
			output.WriteLine(line);
		}
		catch (Exception) {
			// The window it wrote to is gone.
		}

		log.WriteLine(line);
	}

	private static string Short(string text) {
		var line = text.ReplaceLineEndings(" ").Trim();
		return line.Length <= 80 ? line : line[..80] + "...";
	}

	private void Publish(bool force = false) {
		var now = Environment.TickCount64;

		if (!force && now < nextPublish) {
			return;
		}

		nextPublish = now + 300;

		var status = new GameEventsStatus {
			Owner = Environment.ProcessId,
			At = DateTime.UtcNow,
			Phase = phase,
			Error = error,
			Width = window.Client.Width,
			Height = window.Client.Height,
			Size = side,
			PeriodMs = options.PeriodMs,
			Grid = options.Grid,
			Ai = config.Ai,
			AsksToday = store.AsksToday(),
			MaxAsks = config.MaxAsksPerDay,
			Stopped = config.Ai ? stopReason : null,
			Frames = capture?.Frames ?? 0,
			Reads = reads,
			Recording = recording ? recorder.Folder : null,
			RecordProblem = config.Record ? recordProblem : null,
			RecordedFrames = recordedFrames,
			RequestId = requestId,
			RequestOk = requestOk,
			RequestMessage = requestMessage
		};

		if (phase == "watching" && window.Client.Width > 0 && window.Client.Height > 0) {
			foreach (var square in squares) {
				status.Squares.Add(new SquareStatus {
					X = (square.Rect.X - window.Client.X + square.Rect.Width / 2.0) / window.Client.Width,
					Y = (square.Rect.Y - window.Client.Y + square.Rect.Height / 2.0) / window.Client.Height,
					Size = square.Rect.Height / (double)window.Client.Height,
					Colors = square.Signature is { } signature ? SquareSignature.Hex(signature) : ""
				});
			}
		}

		foreach (var gameEvent in config.Events) {
			runs.TryGetValue(gameEvent.Name, out var run);

			status.Events.Add(new GameEventStatus {
				Name = gameEvent.Name,
				Enabled = gameEvent.Enabled,
				Grid = GridOf(gameEvent),
				Calibrated = gameEvent.Grid is not null,
				Every = gameEvent.Every,
				State = run?.State,
				Since = run?.Since,
				Source = run?.Source,
				Asking = run?.Asking ?? false,
				Yes = run?.Samples.Count(sample => sample.Answer) ?? 0,
				No = run?.Samples.Count(sample => !sample.Answer) ?? 0
			});
		}

		shared.Write(status);
	}
}
