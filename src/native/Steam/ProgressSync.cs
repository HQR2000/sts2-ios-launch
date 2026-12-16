#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PortSteam;

namespace PortCloudSaves;

// Only the profile selector and permanent progress use Steam-first conflict resolution.
// Runs, history and preferences keep their existing conflict policy.
sealed partial class PortCloudStore
{
	const string Selector = "profile.save";
	static string ProgressPath(int slot) => $"profile{slot}/saves/progress.save";
	static readonly string[] ProgressFiles = { ProgressPath(1), ProgressPath(2), ProgressPath(3), Selector };
	static bool IsProgress(string path) => Array.IndexOf(ProgressFiles, path) >= 0;

	// Last acknowledged content, separate from the optimistic view exposed to the game.
	readonly Dictionary<string, string> _hashes = new(StringComparer.Ordinal);
	volatile int _loadedSlot;
	volatile bool _readOk;
	volatile bool _awaitingLoad;
	public volatile bool ProgressVerified;
	public int LoadedSlot => _loadedSlot;
	public bool CanPush => !_differentAccount && !_awaitingLoad;
	static bool HasSlots(IEnumerable<string> paths) => paths.Any(p => p != Selector && IsProgress(p));

	void CheckAccount()
	{
		if (_differentAccount)
			throw new InvalidDataException("Local saves belong to another account. Check the Steam account before transferring saves.");
	}

	// A selector alone is not progress. Reject incomplete listings before any mirroring,
	// including the game's own deletion of files that are missing on the remote.
	void CheckListing(Dictionary<string, CloudFile> cloud)
	{
		CheckAccount();
		if (HasSlots(cloud.Keys)) return;
		bool knownProgress;
		lock (_lock) knownProgress = HasSlots(_synced.Keys);
		if (cloud.Count != 0 || knownProgress)
			throw new InvalidDataException("No unmodded progress found on Steam. Local saves kept. Check your account and game version.");
	}

	void CheckSelection(Dictionary<string, CloudFile> cloud, Dictionary<string, byte[]> downloads,
		Dictionary<string, byte[]>? uploads = null)
	{
		if (!HasSlots(cloud.Keys)) return;
		int slot = 1; // the game defaults to slot 1 when no selector exists
		if (downloads.TryGetValue(Selector, out var bytes) || uploads?.TryGetValue(Selector, out bytes) == true)
			slot = InspectProgress(Selector, bytes!);
		else if (cloud.ContainsKey(Selector))
			slot = InspectProgress(Selector, File.ReadAllBytes(Abs(Selector)));
		if (!cloud.ContainsKey(ProgressPath(slot)) && uploads?.ContainsKey(ProgressPath(slot)) != true)
			throw new InvalidDataException($"Missing progress for profile {slot} on Steam. Local saves kept.");
	}

	void Track(string path, long timestamp, string? sha)
	{
		_synced[path] = timestamp;
		if (IsProgress(path) && !string.IsNullOrEmpty(sha)) _hashes[path] = sha;
	}

	void Forget(string path)
	{
		_synced.Remove(path);
		_hashes.Remove(path);
	}

	static int InspectProgress(string path, byte[] data)
	{
		using var doc = JsonDocument.Parse(data);
		var root = doc.RootElement;
		if (root.ValueKind != JsonValueKind.Object)
			throw new InvalidDataException($"Invalid save: {path}");
		if (path == Selector)
		{
			if (!root.TryGetProperty("last_profile_id", out var id) || !id.TryGetInt32(out int slot) || slot is < 1 or > 3)
				throw new InvalidDataException("Invalid Steam profile number.");
			return slot;
		}
		if (!root.TryGetProperty("schema_version", out var schema) || !schema.TryGetInt32(out int version)
			|| !root.TryGetProperty("character_stats", out var stats) || stats.ValueKind != JsonValueKind.Array
			|| !root.TryGetProperty("epochs", out var epochs) || epochs.ValueKind != JsonValueKind.Array)
			throw new InvalidDataException($"Incomplete progress: {path}");
		var levels = stats.EnumerateArray().Select(c => c.TryGetProperty("max_ascension", out var a) ? a.GetInt32() : 0);
		int mp = root.TryGetProperty("max_multiplayer_ascension", out var multi) ? multi.GetInt32() : 0;
		PortCloud.Log($"{path}: schema={version} epochs={epochs.GetArrayLength()} maxAscensions=[{string.Join(",", levels)}] multiplayer={mp}");
		return 0;
	}

	static string Validate(CloudFile file, byte[] bytes)
	{
		string sha = Sha(bytes);
		if (!string.IsNullOrEmpty(file.Sha) && !SameSha(file.Sha, sha))
			throw new InvalidDataException($"Steam download checksum mismatch: {file.Name}");
		if (IsProgress(file.Name)) InspectProgress(file.Name, bytes);
		return sha;
	}

	// Developer connectivity check: verify the selected Steam save in memory only.
	// No local file access, reconciliation, uploads or "verified" status changes.
	internal static async Task<int> CheckRemoteProgressAsync(SteamCm cm, CancellationToken ct)
	{
		var files = await SteamApi.EnumerateAsync(cm, ct).ConfigureAwait(false);
		var cloud = files.Where(f => IsProgress(f.Name)).ToDictionary(f => f.Name, StringComparer.Ordinal);
		PortCloud.Log($"read-only check: {files.Count} cloud files, {cloud.Count} profile and progress files");
		int slot = 1;
		if (cloud.TryGetValue(Selector, out var selector))
		{
			var data = await SteamApi.DownloadAsync(cm, Selector, ct).ConfigureAwait(false);
			Validate(selector, data);
			slot = InspectProgress(Selector, data);
		}
		if (!cloud.TryGetValue(ProgressPath(slot), out var progress))
			throw new InvalidDataException("No Steam progress for the selected profile.");
		Validate(progress, await SteamApi.DownloadAsync(cm, progress.Name, ct).ConfigureAwait(false));
		return slot;
	}

	// A timestamp alone cannot resolve same-second changes. An old state.json without
	// hashes is upgraded after a verified match. Until then preserve Steam on ambiguity.
	async Task<int> SyncProgressAsync(Dictionary<string, CloudFile> cloud, bool inGame, CancellationToken ct)
	{
		ProgressVerified = false;
		CheckListing(cloud);
		if (!inGame && cloud.Count == 0 && _firstSync) return 0; // the game's initial bulk upload

		var cm = await Session!.EnsureAsync(ct).ConfigureAwait(false);
		var downloads = new Dictionary<string, byte[]>();
		var uploads = new Dictionary<string, byte[]>();
		var replaced = new List<string>();
		foreach (string path in ProgressFiles)
		{
			ct.ThrowIfCancellationRequested();
			byte[]? local = File.Exists(Abs(path)) ? await File.ReadAllBytesAsync(Abs(path), ct).ConfigureAwait(false) : null;
			string? sha = local == null ? null : Sha(local);
			if (!cloud.TryGetValue(path, out var remote))
			{
				if (local == null) { Forget(path); continue; }
				// Don't resurrect an explicitly deleted profile or push an unrelated local
				// slot on first sign-in. Preserve it in a backup before the game mirrors Steam.
				if ((_firstSync && cloud.Count > 0) || _synced.ContainsKey(path))
				{
					if (inGame) { lock (_lock) _held.Add(path); }
					else replaced.Add(path);
					continue;
				}
				InspectProgress(path, local);
				uploads.Add(path, local);
				continue;
			}
			byte[]? bytes = null;
			if (string.IsNullOrEmpty(remote.Sha))
			{
				bytes = await SteamApi.DownloadAsync(cm, path, ct).ConfigureAwait(false);
				remote.Sha = Validate(remote, bytes);
			}
			if (local != null && SameSha(remote.Sha, sha!))
			{
				InspectProgress(path, local);
				Track(path, remote.Timestamp, sha);
				if (!inGame) SetLocalTs(path, remote.Timestamp);
				continue;
			}
			bool failedRead = inGame && !_readOk && path == ProgressPath(_loadedSlot);
			if (local != null && !failedRead && _hashes.TryGetValue(path, out var baseline) && SameSha(remote.Sha, baseline))
			{
				// Only the phone changed.
				InspectProgress(path, local);
				uploads.Add(path, local);
				continue;
			}
			if (inGame)
			{
				lock (_lock) _held.Add(path);
				continue;
			}
			bytes ??= await SteamApi.DownloadAsync(cm, path, ct).ConfigureAwait(false);
			Validate(remote, bytes);
			downloads.Add(path, bytes);
			if (local != null) replaced.Add(path);
		}
		// Finish validating the entire set before changing any progress file.
		if (!inGame || HeldCount == 0) CheckSelection(cloud, downloads, uploads);
		if (replaced.Count > 0)
		{
			var backup = NewBackupDir("before-progress");
			foreach (var path in replaced) WriteBackup(backup, path, File.ReadAllBytes(Abs(path)));
		}
		ct.ThrowIfCancellationRequested();
		foreach (var (path, data) in downloads) InstallDownload(cloud[path], data);
		foreach (var (path, data) in uploads)
		{
			long ts = LocalTs(path) ?? throw new IOException($"Local save changed: {path}");
			if (inGame && !data.AsSpan().SequenceEqual(File.ReadAllBytes(Abs(path))))
				throw new IOException($"Local save changed during reconnect: {path}");
			bool sent = await SteamApi.UploadAsync(cm, path, data, ts, 0, ct).ConfigureAwait(false);
			if (!sent && cloud.TryGetValue(path, out var old)) ts = old.Timestamp;
			var file = new CloudFile { Name = path, Timestamp = ts, Size = data.Length, Sha = Sha(data) };
			lock (_lock) { _cloud[path] = file; Track(path, ts, file.Sha); }
		}
		return uploads.Count;
	}

	void InstallDownload(CloudFile remote, byte[] data)
	{
		string path = remote.Name;
		var abs = Abs(path);
		Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
		File.WriteAllBytes(abs + ".port_tmp", data);
		File.Move(abs + ".port_tmp", abs, true);
		SetLocalTs(path, remote.Timestamp);
		lock (_lock) Track(path, remote.Timestamp, remote.Sha ?? Sha(data));
	}

	// InitProgressData runs after the startup cloud task returns. A failed parse can
	// create a new default save synchronously. Don't send it over the good Steam copy.
	public void ExpectLoad()
	{
		ProgressVerified = false;
		_awaitingLoad = true;
	}

	public void ProgressLoaded(int slot, bool success)
	{
		_loadedSlot = slot;
		_readOk = success;
		if (!Online) return;
		if (_awaitingLoad) { VerifyLoadedProgress(); return; }
		// Profile switch: the selector is a new local edit, but the selected
		// slot still needs its own successful read. Never reuse the previous verdict.
		ProgressVerified = false;
		string path = ProgressPath(slot);
		string? expected;
		lock (_lock) _hashes.TryGetValue(path, out expected);
		if (expected == null) return;
		if (!success) { FailVerification($"Profile {slot} failed to load."); return; }
		try { ProgressVerified = SameSha(expected, Sha(File.ReadAllBytes(Abs(path)))); }
		catch (IOException e) { FailVerification(e.Message); }
	}

	public void VerifyLoadedProgress()
	{
		try
		{
			int slot = _loadedSlot;
			if (slot is < 1 or > 3) throw new InvalidDataException("No active profile.");
			string path = ProgressPath(slot);
			string? expectedSelector, expectedSave;
			bool hasSlots;
			lock (_lock)
			{
				hasSlots = HasSlots(_hashes.Keys);
				_hashes.TryGetValue(Selector, out expectedSelector);
				_hashes.TryGetValue(path, out expectedSave);
			}
			if (expectedSelector != null)
			{
				var selector = File.ReadAllBytes(Abs(Selector));
				if (!SameSha(expectedSelector, Sha(selector)) || InspectProgress(Selector, selector) != slot)
					throw new InvalidDataException("Active profile does not match the synced profile.");
			}
			if (expectedSave == null && !hasSlots)
			{
				// Fresh, empty Steam account. Allow initial uploads without claiming that
				// existing unlocks have been verified.
				_awaitingLoad = false;
				ProgressVerified = false;
				Kick();
				return;
			}
			if (!_readOk || expectedSave == null || !SameSha(expectedSave, Sha(File.ReadAllBytes(Abs(path)))))
				throw new InvalidDataException($"Profile {slot} progress could not be loaded. Check the game version.");
			_awaitingLoad = false;
			ProgressVerified = true;
			SaveState();
			PortCloud.Log($"progress verified: profile{slot}");
			if (PendingCount == 0 && HeldCount == 0) Interlocked.Exchange(ref LastSyncUnix, Now());
			Kick();
		}
		catch (Exception e) { FailVerification(e.Message); }
	}

	void FailVerification(string reason)
	{
		ProgressVerified = false;
		_awaitingLoad = true;
		lock (_lock)
			foreach (var path in ProgressFiles) _pending.Remove(path);
		SaveState();
		LastError = reason;
		PortCloud.Log("progress verification failed: " + reason);
	}
}
