// Exercise the real store against a disposable directory and an in-memory Steam account.
using System.Security.Cryptography;

namespace Godot { }
namespace MegaCrit.Sts2.Core.Saves { interface ICloudSaveStore { } }
namespace MegaCrit.Sts2.Core.Saves.Managers
{
	static class ProfileSaveManager
	{
		public const string ProfilePath = "profile.save";
		public static string GetProfileSavePath(bool modded) => ProfilePath;
	}
	static class ProgressSaveManager { public static string GetProgressPathForProfile(int i) => $"profile{i}/saves/progress.save"; }
	static class PrefsSaveManager { public static string GetPrefsPath(int i) => $"profile{i}/saves/prefs.save"; }
	static class RunSaveManager { public static string GetRunSavePath(int i, string file) => $"profile{i}/saves/{file}"; }
	static class RunHistorySaveManager { public static string GetHistoryPath(int i) => $"profile{i}/saves/history"; }
}
namespace PortCloudSaves
{
	static class PortCloud { public static void Log(string text) => Console.WriteLine(text); }
	sealed class Credentials
	{
		public ulong SteamId = 42;
		public const string DeviceName = "test";
		public string AccountName = "", RefreshToken = "";
		public byte[] MachineId => [];
	}
}
namespace PortSteam
{
	sealed class SteamException : Exception { public int Result => 3; public bool IsAuthFailure => false; }
	sealed class SteamCm
	{
		public ulong SteamId = 42;
		public bool IsLoggedOn { get; private set; }
		public void Disconnect() => IsLoggedOn = false;
		public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;
		public Task LogOnAsync(string account, string token, byte[] id, string name, CancellationToken ct)
		{
			IsLoggedOn = true;
			return Task.CompletedTask;
		}
	}
	sealed class CloudFile
	{
		public string Name = "";
		public long Timestamp;
		public int Size;
		public string? Sha;
	}
	static class SteamApi
	{
		public static readonly Dictionary<string, byte[]> Files = new();
		public static int Writes;
		public static string? Corrupt;
		public const long Timestamp = 1720000000;
		public static Task<List<CloudFile>> EnumerateAsync(SteamCm cm, CancellationToken ct) =>
			Task.FromResult(Files.Select(f => new CloudFile
			{
				Name = f.Key, Timestamp = Timestamp, Size = f.Value.Length,
				Sha = Convert.ToHexString(SHA1.HashData(f.Value)).ToLowerInvariant()
			}).ToList());
		public static Task<byte[]> DownloadAsync(SteamCm cm, string path, CancellationToken ct = default) =>
			Task.FromResult(path == Corrupt ? new byte[] { 0 } : Files[path]);
		public static Task<bool> UploadAsync(SteamCm cm, string path, byte[] data, long ts, ulong batch, CancellationToken ct = default)
		{
			Files[path] = data;
			Writes++;
			return Task.FromResult(true);
		}
		public static Task DeleteAsync(SteamCm cm, string path, ulong batch, CancellationToken ct = default)
		{
			Files.Remove(path);
			Writes++;
			return Task.CompletedTask;
		}
		public static Task<ulong> BeginBatchAsync(SteamCm cm, string name, IEnumerable<string> up, IEnumerable<string> del, CancellationToken ct = default) => Task.FromResult(1UL);
		public static Task CompleteBatchAsync(SteamCm cm, ulong batch, bool ok, CancellationToken ct = default) => Task.CompletedTask;
	}
}
