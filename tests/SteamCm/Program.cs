// Offline regression tests. Run with tests/check.sh
using System.Collections.Concurrent;
using System.Net.Sockets;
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
await Test("directory TLS reset, secure backup and live directory recovery", Reset);
await Test("directory deadline is independent of caller cancellation", DirectoryDeadline);
await Test("empty, malformed and untrusted directories fail safely", Errors);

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
		return DirectoryJson("a.steamserver.net:27020", "a.steamserver.net:443", "b.steamserver.net:27018", "b.steamserver.net:27018",
			"c.steamserver.net:443", "a.steamserver.net:27019", "user@invalid.steamserver.net:443", "invalid.steamserver.net/path");
	}, (ws, uri, ct) =>
	{
		tried.Add($"{uri.Host}:{uri.Port}");
		if (loads == 1) throw new IOException("private diagnostic detail");
		return Task.CompletedTask;
	});
	await Expect<IOException>(() => connector.OpenAsync(default));
	Check(tried.SequenceEqual(["a.steamserver.net:443", "c.steamserver.net:443", "b.steamserver.net:27018", "a.steamserver.net:27020"]),
		"unexpected candidates " + string.Join(", ", tried));
	using var next = (await connector.OpenAsync(default)).Socket;
	Check(loads == 2 && tried.Last() == "a.steamserver.net:27019", "did not refresh and rotate the failed list");
	using var cached = (await connector.OpenAsync(default)).Socket;
	Check(loads == 2 && tried.Count == 6, "a fast success should reuse the directory and start only one handshake");
}

async Task Stagger()
{
	var sockets = new List<ClientWebSocket>();
	CancellationToken first = default;
	var connector = new SteamCmConnector(_ => DirectoryJson("a.steamserver.net:443", "b.steamserver.net:443"), (ws, uri, ct) =>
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
	var connector = new SteamCmConnector(_ => DirectoryJson("a.steamserver.net", "b.steamserver.net"), (ws, uri, ct) =>
		uri.Host == "a.steamserver.net" ? Task.Delay(-1, ct) : Task.CompletedTask, staggerMs: 40);
	var first = connector.OpenAsync(default);
	using var secondWinner = (await connector.OpenAsync(default)).Socket;
	using var firstWinner = (await first).Socket;
	Check(firstWinner != secondWinner, "clients shared a socket");
}

async Task Timeout()
{
	var sockets = new List<ClientWebSocket>();
	int peak = 0;
	var connector = new SteamCmConnector(_ => DirectoryJson("a.steamserver.net", "b.steamserver.net", "c.steamserver.net", "d.steamserver.net", "e.steamserver.net"), (ws, uri, ct) =>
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
		return DirectoryJson("a.steamserver.net", "b.steamserver.net", "c.steamserver.net");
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
	var connector = new SteamCmConnector(_ => DirectoryJson("a.steamserver.net", "b.steamserver.net"), (ws, uri, ct) =>
	{
		sockets.Add(ws);
		if (sockets.Count == 2) simultaneous.SetResult();
		return simultaneous.Task;
	}, staggerMs: 1);
	using var winner = (await connector.OpenAsync(default)).Socket;
	Check(sockets.Single(ws => ws.State != WebSocketState.Closed) == winner, "two winners or wrong socket disposed");
}

async Task Reset()
{
	int loads = 0;
	var tried = new List<Uri>();
	var connector = new SteamCmConnector(_ => ++loads == 1
		? throw new HttpRequestException("private diagnostic detail", new IOException("TLS", new SocketException((int)SocketError.ConnectionReset)))
		: DirectoryJson("live.steamserver.net:27019"), (_, uri, _) =>
	{
		tried.Add(uri);
		if (tried.Count == 1) throw new IOException("first backup unavailable");
		return Task.CompletedTask;
	});
	using var first = (await connector.OpenAsync(default)).Socket;
	Check(tried.Count == 2 && tried[0].Host != tried[1].Host && tried.All(IsBackup), "unexpected backup endpoints");
	Check(logs.Any(l => l.Contains("directory failed: socket ConnectionReset") && l.Contains("WSS/443")), "reset not diagnosed");
	using var second = (await connector.OpenAsync(default)).Socket;
	Check(loads == 2 && tried.Last().Host == "live.steamserver.net", "backup list replaced live discovery");
}

static bool IsBackup(Uri uri) => uri.Scheme == "wss" && uri.Port == 443 &&
	uri.AbsolutePath == "/cmsocket/" && uri.Host.EndsWith(".steamserver.net", StringComparison.Ordinal) &&
	uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "";

async Task DirectoryDeadline()
{
	int calls = 0;
	var waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
	var slow = new SteamCmConnector(_ => waiting.Task, (_, uri, _) =>
	{
		Check(IsBackup(uri), "insecure fallback");
		calls++;
		return Task.CompletedTask;
	}, directoryTimeoutMs: 40);
	using var winner = (await slow.OpenAsync(default)).Socket;
	Check(calls == 1, "stalled directory consumed the handshake budget");
	using var outer = new CancellationTokenSource();
	var canceled = slow.OpenAsync(outer.Token);
	outer.Cancel();
	await Expect<OperationCanceledException>(() => canceled);
	Check(calls == 1, "cancellation triggered a backup connection");
	waiting.SetResult("{}");
}

async Task Errors()
{
	foreach (var invalid in new[] { "{}", "not-json", await DirectoryJson(),
		await DirectoryJson("notsteamserver.net", "steamserver.net.example.org", "127.0.0.1",
			"user@bad.steamserver.net", "bad.steamserver.net/private", "bad.steamserver.net?token") })
	{
		var tried = new List<Uri>();
		var connector = new SteamCmConnector(_ => Task.FromResult(invalid), (_, uri, _) =>
		{
			tried.Add(uri);
			throw new IOException("private diagnostic detail");
		});
		await Expect<IOException>(() => connector.OpenAsync(default));
		Check(tried.Count == 4 && tried.All(IsBackup) && tried.All(u => u.Host != "bad.steamserver.net"),
			"untrusted destination or unbounded fallback");
	}
	Check(!logs.Any(l => l.Contains("private diagnostic detail")), "external error message leaked");
}
