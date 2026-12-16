using PortCloudSaves;
using PortSteam;
using System.Text;
using System.Text.Json;

var sandbox = Directory.CreateTempSubdirectory("port-progress-");
var root = Path.Combine(sandbox.FullName, "phone");
var state = Path.Combine(sandbox.FullName, "state");
var ct = CancellationToken.None;
var cloud = SteamApi.Files;
const string selector = "profile.save";
string Slot(int n) => $"profile{n}/saves/progress.save";
string Local(string path) => Path.Combine(root, path);
byte[] Progress(int level) => JsonSerializer.SerializeToUtf8Bytes(new {
	schema_version = 24, epochs = new[] { new { id = "unlocked" } },
	character_stats = new[] { new { id = "hero", max_ascension = level } }, max_multiplayer_ascension = level
});
void Write(string path, byte[] data)
{
	Directory.CreateDirectory(Path.GetDirectoryName(Local(path))!);
	File.WriteAllBytes(Local(path), data);
	File.SetLastWriteTimeUtc(Local(path), DateTimeOffset.FromUnixTimeSeconds(SteamApi.Timestamp).UtcDateTime);
}
PortCloudStore Store() => new(root, "user://default/1", state) { Session = new SteamSession(new Credentials()), ConnectionLost = _ => { } };
async Task<PortCloudStore> Startup()
{
	var store = Store();
	await store.GoOnlineAsync(ct);
	await store.ReconcileAsync(ct);
	store.Online = true;
	store.SnapshotState();
	return store;
}
void Check(bool ok, string test)
{
	if (!ok) throw new Exception(test);
	Console.WriteLine($"PASS {test}");
}
try
{
	SteamSession.SimulateOffline = () => false;
	Write(Slot(1), Progress(1));
	var empty = Store();
	await empty.GoOnlineAsync(ct);
	await empty.ReconcileAsync(ct);
	empty.Online = true;
	Check(empty.NeedsInitialUpload, "empty Steam account keeps phone-only progress without profile.save");
	cloud[selector] = Encoding.UTF8.GetBytes("""{"last_profile_id":2}""");
	foreach (int n in new[] { 1, 2, 3 }) cloud[Slot(n)] = Progress(n);
	Check(await PortCloudStore.CheckRemoteProgressAsync(new SteamCm(), ct) == 2 &&
		SteamApi.Writes == 0 && !File.Exists(Local(Slot(2))) && !File.Exists(Local(selector)),
		"read-only check selects the Steam profile without syncing");
	SteamApi.Corrupt = Slot(2);
	try { await PortCloudStore.CheckRemoteProgressAsync(new SteamCm(), ct); throw new Exception("accepted corrupted remote progress"); }
	catch (InvalidDataException) { }
	SteamApi.Corrupt = null;
	Check(SteamApi.Writes == 0 && !File.Exists(Local(Slot(2))), "failed read-only check never uploads or restores");
	var store = await Startup();
	Check(!store.ProgressVerified && store.LastSyncUnix == 0, "don't claim success before the game loads");
	store.ProgressLoaded(2, true);
	Check(store.ProgressVerified && cloud.All(f => File.ReadAllBytes(Local(f.Key)).SequenceEqual(f.Value)), "first sync and all three slots");
	cloud[Slot(2)] = Progress(5);
	store = await Startup();
	store.ProgressLoaded(2, true);
	Check(store.ProgressVerified && File.ReadAllBytes(Local(Slot(2))).SequenceEqual(Progress(5)), "same timestamp, changed Steam hash");
	Write(Slot(2), Progress(6));
	store = await Startup();
	store.ProgressLoaded(2, true);
	Check(store.ProgressVerified && cloud[Slot(2)].SequenceEqual(Progress(6)) && SteamApi.Writes == 1, "same timestamp, phone-only change uploads");
	Write(Slot(2), Progress(7));
	cloud[Slot(2)] = Progress(8);
	store = Store();
	store.ProgressLoaded(2, true);
	await store.GoOnlineAsync(ct);
	var resume = await store.ResumeAsync(ct);
	Check(resume.Held == 1 && !store.ProgressVerified && SteamApi.Writes == 1, "offline conflict waits for main menu");
	Write(Slot(2), Progress(9));
	store.WriteFile(Slot(2), Progress(9));
	Check(store.PendingCount == 0 && store.HeldCount == 1, "continued play cannot displace held progress");
	Check(await store.PullHeldAsync(_ => Task.FromResult(0), ct) == 0 && store.HeldCount == 1, "leaving menu during download defers install");
	await store.PullHeldAsync(commit => Task.FromResult(commit()), ct);
	store.ProgressLoaded(2, true);
	Check(store.ProgressVerified && File.ReadAllBytes(Local(Slot(2))).SequenceEqual(Progress(8)) &&
		Directory.GetFiles(state, "progress.save", SearchOption.AllDirectories).Any(f => File.ReadAllBytes(f).SequenceEqual(Progress(9))),
		"Steam wins and latest local copy is backed up");
	cloud[Slot(1)] = Progress(7);
	cloud[Slot(3)] = Progress(8);
	SteamApi.Corrupt = Slot(3);
	try { await Startup(); throw new Exception("accepted corrupted download"); }
	catch (InvalidDataException) { }
	Check(File.ReadAllBytes(Local(Slot(1))).SequenceEqual(Progress(1)), "bad download leaves all profiles intact");
	SteamApi.Corrupt = null;
	store = await Startup();
	store.ProgressLoaded(1, true);
	Check(!store.ProgressVerified && store.LastError != null, "wrong active slot fails verification");
	store = await Startup();
	Write(Slot(2), Progress(0));
	store.WriteFile(Slot(2), Progress(0));
	store.ProgressLoaded(2, false);
	Check(!store.ProgressVerified && store.LastError != null && SteamApi.Writes == 1, "failed game load keeps fallback save off Steam");
	Check(!store.CanPush && store.PendingCount == 0, "block push of fallback progress");
	store = await Startup();
	store.ProgressLoaded(2, true);
	Check(store.ProgressVerified && cloud[Slot(2)].SequenceEqual(Progress(8)) && SteamApi.Writes == 1, "failed load cannot overwrite Steam after restart");
	cloud[Slot(3)] = Progress(10);
	SteamApi.Corrupt = Slot(3);
	try { await store.PullAllAsync((_,_) => { }, ct); throw new Exception("accepted corrupted manual pull"); }
	catch (InvalidDataException) { }
	Check(File.ReadAllBytes(Local(Slot(3))).SequenceEqual(Progress(8)), "manual pull verifies before replacing files");
	SteamApi.Corrupt = null;
	await store.PullAllAsync((_,_) => { }, ct);
	Check(!store.ProgressVerified && !store.CanPush, "manual pull waits for the game to read progress");
	store.ProgressLoaded(2, true);
	Check(store.ProgressVerified && File.ReadAllBytes(Local(Slot(3))).SequenceEqual(Progress(10)), "manual pull and reload");
	store = Store();
	store.Session!.Cm.SteamId = 777;
	try { await store.GoOnlineAsync(ct); throw new Exception("accepted unrelated account"); }
	catch (InvalidDataException) { }
	Check(!store.Session.Cm.IsLoggedOn, "wrong Steam account disconnects");
	store = Store();
	store.Session!.Creds.SteamId = store.Session.Cm.SteamId = 99;
	try { await store.PullAllAsync((_,_) => { }, ct); throw new Exception("cross-account pull"); }
	catch (InvalidDataException) { }
	Check(!store.CanPush, "manual transfers check persisted ownership");
	store = Store();
	cloud[selector] = Encoding.UTF8.GetBytes("""{"last_profile_id":3}""");
	cloud.Remove(Slot(3));
	try { await Startup(); throw new Exception("accepted missing selected slot"); }
	catch (InvalidDataException) { }
	Check(File.ReadAllBytes(Local(Slot(3))).SequenceEqual(Progress(10)), "missing selected slot preserves local progress");
	cloud.Clear();
	cloud[selector] = Encoding.UTF8.GetBytes("""{"last_profile_id":2}""");
	try { await store.PullAllAsync((_,_) => { }, ct); throw new Exception("selector-only pull"); }
	catch (InvalidDataException) { }
	Check(File.Exists(Local(Slot(2))), "selector-only Steam listing does not erase the phone");
	cloud.Clear();
	cloud["modded/" + Slot(1)] = Progress(10);
	try { await Startup(); throw new Exception("accepted modded-only listing"); }
	catch (InvalidDataException) { }
	Check(SteamApi.Writes == 1 && File.Exists(Local(Slot(2))), "unrecognized cloud layout is non-destructive");
}
finally { sandbox.Delete(true); }
