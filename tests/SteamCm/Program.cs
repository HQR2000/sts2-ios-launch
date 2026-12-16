// Offline regression tests. Run with tests/check.sh
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using PortSteam;

var logs = new ConcurrentQueue<string>();
SteamCm.Log = logs.Enqueue;
await Test("advertised ports, distinct hosts, rotation and refresh", Schedule);
await Test("staggered handshakes and single winner", Stagger);
await Test("overlapping clients keep distinct candidates", Overlap);
await Test("bounded concurrency, timeout and cleanup", Timeout);
await Test("caller cancellation and directory refresh", Cancel);
await Test("two concurrent successes", Tie);
await Test("empty directory and redacted errors", Errors);

static async Task Test(string name, Func<Task> run)
{
	await run().WaitAsync(TimeSpan.FromSeconds(5));
	Console.WriteLine($"PASS {name}");
}

static void Check(bool ok, string detail)
{
	if (!ok) throw new Exception(detail);
}

static async Task Expect<T>(Func<Task> run) where T : Exception
{
	try { await run(); }
	catch (T) { return; }
	throw new Exception($"Expected {typeof(T).Name}");
}

static Task<string> DirectoryJson(params string[] endpoints) =>
	Task.FromResult(JsonSerializer.Serialize(new
	{
		response = new { serverlist = endpoints.Select(endpoint => new { type = "websockets", endpoint }) }
	}));

async Task Schedule()
{
	int loads = 0;
	var tried = new List<string>();
	var connector = new SteamCmConnector(_ =>
	{
		loads++;
		return DirectoryJson("a.test:27020", "a.test:443", "b.test:27018", "b.test:27018",
			"c.test:443", "a.test:27019", "user@invalid.test:443", "invalid.test/path");
	}, (ws, uri, ct) =>
	{
		tried.Add($"{uri.Host}:{uri.Port}");
		if (loads == 1) throw new IOException("private diagnostic detail");
		return Task.CompletedTask;
	});
	await Expect<IOException>(() => connector.OpenAsync(default));
	Check(tried.SequenceEqual(["a.test:443", "c.test:443", "b.test:27018", "a.test:27020"]),
		"unexpected candidates " + string.Join(", ", tried));
	using var next = (await connector.OpenAsync(default)).Socket;
	Check(loads == 2 && tried.Last() == "a.test:27019", "did not refresh and rotate the failed list");
	using var cached = (await connector.OpenAsync(default)).Socket;
	Check(loads == 2 && tried.Count == 6, "a fast success should reuse the directory and start only one handshake");
}

async Task Stagger()
{
	var sockets = new List<ClientWebSocket>();
	CancellationToken first = default;
	var connector = new SteamCmConnector(_ => DirectoryJson("a.test:443", "b.test:443"), (ws, uri, ct) =>
	{
		sockets.Add(ws);
		if (sockets.Count == 2) return Task.CompletedTask;
		first = ct;
		return Task.Delay(-1, ct);
	}, staggerMs: 40);
	var opening = connector.OpenAsync(default);
	Check(sockets.Count == 1, "second handshake started immediately");
	using var winner = (await opening).Socket;
	Check(winner == sockets[1] && winner.State != WebSocketState.Closed, "wrong or disposed winner");
	Check(first.IsCancellationRequested && sockets[0].State == WebSocketState.Closed, "losing socket still active");
}

async Task Overlap()
{
	var connector = new SteamCmConnector(_ => DirectoryJson("a.test", "b.test"), (ws, uri, ct) =>
		uri.Host == "a.test" ? Task.Delay(-1, ct) : Task.CompletedTask, staggerMs: 40);
	var first = connector.OpenAsync(default);
	using var secondWinner = (await connector.OpenAsync(default)).Socket;
	using var firstWinner = (await first).Socket;
	Check(firstWinner != secondWinner, "clients shared a socket");
}

async Task Timeout()
{
	var sockets = new List<ClientWebSocket>();
	int peak = 0;
	var connector = new SteamCmConnector(_ => DirectoryJson("a.test", "b.test", "c.test", "d.test", "e.test"), (ws, uri, ct) =>
	{
		sockets.Add(ws);
		peak = Math.Max(peak, sockets.Count(s => s.State != WebSocketState.Closed));
		return Task.Delay(-1, ct);
	}, staggerMs: 1, timeoutMs: 80);
	await Expect<IOException>(() => connector.OpenAsync(default));
	Check(peak == 2 && sockets.Count == 4, "handshake concurrency or per-round limit broken");
	Check(sockets.All(s => s.State == WebSocketState.Closed), "timed out socket leaked");
	Check(logs.Any(l => l.Contains("timed out")), "missing timeout diagnostic");
}

async Task Cancel()
{
	var sockets = new List<ClientWebSocket>();
	var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
	int loads = 0;
	var connector = new SteamCmConnector(_ =>
	{
		loads++;
		return DirectoryJson("a.test", "b.test", "c.test");
	}, (ws, uri, ct) =>
	{
		sockets.Add(ws);
		if (sockets.Count == 2) both.SetResult();
		return loads == 1 ? Task.Delay(-1, ct) : Task.CompletedTask;
	}, staggerMs: 1);
	using var cts = new CancellationTokenSource();
	var opening = connector.OpenAsync(cts.Token);
	await both.Task;
	cts.Cancel();
	await Expect<OperationCanceledException>(() => opening);
	Check(sockets.Count == 2 && sockets.All(s => s.State == WebSocketState.Closed), "canceled sockets leaked");
	await Expect<OperationCanceledException>(() => connector.OpenAsync(cts.Token));
	Check(loads == 1, "pre-canceled request did work");
	using var next = (await connector.OpenAsync(default)).Socket;
	Check(loads == 2, "stale directory after cancellation");
}

async Task Tie()
{
	var sockets = new List<ClientWebSocket>();
	var simultaneous = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
	var connector = new SteamCmConnector(_ => DirectoryJson("a.test", "b.test"), (ws, uri, ct) =>
	{
		sockets.Add(ws);
		if (sockets.Count == 2) simultaneous.SetResult();
		return simultaneous.Task;
	}, staggerMs: 1);
	using var winner = (await connector.OpenAsync(default)).Socket;
	Check(sockets.Single(ws => ws.State != WebSocketState.Closed) == winner, "two winners or wrong socket disposed");
}

async Task Errors()
{
	var empty = new SteamCmConnector(_ => DirectoryJson(), (_, _, _) => throw new Exception("unexpected dial"));
	await Expect<IOException>(() => empty.OpenAsync(default));
	Check(logs.Any(l => l.Contains("directory failed:")), "directory error not reported");
	Check(!logs.Any(l => l.Contains("private diagnostic detail")), "external error message leaked");
}
