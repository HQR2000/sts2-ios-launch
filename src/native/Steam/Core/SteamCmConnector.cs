#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PortSteam;

// Race only the WSS handshake. No Steam protocol messages or credentials go to the other candidates.
internal sealed class SteamCmConnector(
	Func<CancellationToken, Task<string>> directory,
	Func<ClientWebSocket, Uri, CancellationToken, Task> dial,
	int staggerMs = 250, int timeoutMs = 4000)
{
	Uri[]? _servers;
	int _cursor;

	static Uri[] ParseServers(string json)
	{
		using var doc = JsonDocument.Parse(json);
		var list = new List<Uri>();
		foreach (var s in doc.RootElement.GetProperty("response").GetProperty("serverlist").EnumerateArray())
		{
			if (!s.TryGetProperty("type", out var t) || t.GetString() != "websockets" ||
				!s.TryGetProperty("endpoint", out var field) || field.GetString() is not { Length: > 0 } ep ||
				ep.IndexOfAny(['/', '\\', '?', '#', '@']) >= 0) continue;
			if (Uri.TryCreate($"wss://{ep}/cmsocket/", UriKind.Absolute, out var uri) && uri.Port > 0)
				list.Add(uri);
		}
		if (list.Count == 0) throw new IOException("Steam directory returned no WebSocket CM servers");

		// Prefer advertised 443 endpoints and try another host before more ports on the same host.
		return list.Distinct().OrderByDescending(u => u.Port == 443).GroupBy(u => u.Host)
			.SelectMany(host => host.Select((uri, rank) => (uri, rank)))
			.OrderBy(candidate => candidate.rank).Select(candidate => candidate.uri).ToArray();
	}

	internal static string Failure(Exception e, CancellationToken ct) =>
		ct.IsCancellationRequested ? "caller canceled" :
		e is OperationCanceledException or TimeoutException ? "timed out" :
		e is SteamException se ? $"Steam result {se.Result}" :
		e.GetBaseException() is SocketException socket ? $"socket {socket.SocketErrorCode}" :
		e.GetBaseException().GetType().Name;

	internal async Task<(ClientWebSocket Socket, string Endpoint)> OpenAsync(CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		var servers = Volatile.Read(ref _servers);
		if (servers == null)
		{
			var timer = Stopwatch.StartNew();
			try
			{
				servers = ParseServers(await directory(ct).ConfigureAwait(false));
				Volatile.Write(ref _servers, servers);
			}
			catch (Exception e)
			{
				SteamCm.Log($"[STEAM] directory failed: {Failure(e, ct)} ({timer.ElapsedMilliseconds} ms)");
				throw;
			}
		}

		// Two waves fit inside the startup budget, leaving time for logon and file enumeration.
		using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
		var pending = new List<Task<(ClientWebSocket? Socket, string Endpoint, Exception? Error)>>(2);
		int remaining = Math.Min(4, servers.Length);
		// Each round must try distinct entries even if another CM client is also connecting.
		int cursor = Volatile.Read(ref _cursor);
		Exception? last = null;
		try
		{
			while (remaining > 0 || pending.Count > 0)
			{
				ct.ThrowIfCancellationRequested();
				if (remaining > 0)
				{
					if (pending.Count == 1)
						await Task.WhenAny(pending[0], Task.Delay(staggerMs, race.Token)).ConfigureAwait(false);
					ct.ThrowIfCancellationRequested();
					if (pending.Count == 0 || !pending[0].IsCompleted)
					{
						int index = (int)((uint)cursor++ % (uint)servers.Length);
						Interlocked.Increment(ref _cursor);
						pending.Add(AttemptAsync(servers[index]));
						remaining--;
						if (pending.Count == 1 && remaining > 0) continue;
					}
				}

				var finished = await Task.WhenAny(pending).ConfigureAwait(false);
				var result = await finished.ConfigureAwait(false);
				ct.ThrowIfCancellationRequested();
				pending.Remove(finished);
				if (result.Socket != null) return (result.Socket, result.Endpoint);
				last = result.Error;
			}
			throw new IOException("Could not connect to Steam", last);
		}
		catch
		{
			// The next reconnect must query Steam again. Rotate even if it returns the same list.
			Interlocked.CompareExchange(ref _servers, null, servers);
			throw;
		}
		finally
		{
			race.Cancel();
			foreach (var other in pending)
				(await other.ConfigureAwait(false)).Socket?.Dispose(); // both can succeed at once
		}

		async Task<(ClientWebSocket? Socket, string Endpoint, Exception? Error)> AttemptAsync(Uri uri)
		{
			string ep = $"{uri.Host}:{uri.Port}";
			var timer = Stopwatch.StartNew();
			using var attempt = CancellationTokenSource.CreateLinkedTokenSource(race.Token);
			attempt.CancelAfter(timeoutMs);
			var ws = new ClientWebSocket();
			try
			{
				await dial(ws, uri, attempt.Token).WaitAsync(attempt.Token).ConfigureAwait(false);
				attempt.Token.ThrowIfCancellationRequested();
				return (ws, ep, null);
			}
			catch (Exception e)
			{
				ws.Dispose();
				if (!race.IsCancellationRequested || ct.IsCancellationRequested)
					SteamCm.Log($"[STEAM] connect to {ep} failed: {Failure(e, ct)} ({timer.ElapsedMilliseconds} ms)");
				return (null, ep, e);
			}
		}
	}
}
