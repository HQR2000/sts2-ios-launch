#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Port;
#if STS2_V0111 || STS2_V0113
using LobbyPlayer = MegaCrit.Sts2.Core.Entities.Multiplayer.StartRunLobbyPlayer;
#endif

namespace PortMultiplayer;

// iOS port: multiplayer over the game's ENet (direct IP) transport, which it uses whenever Steamworks isn't
// running. sts2.dll is IL-patched (tools/patcher) so the Join screen asks for the host's IP (the game joins
// 127.0.0.1), hosting reports this device's addresses, and a joining device uses its own player id.
// An iOS host takes up to 6 players (the game's limit is 4): see the "six players" section below.
static class PortMp
{
	const ushort Port = 33771; // NMultiplayerSubmenu.StartENetHost / ENetClientConnectionInitializer
	const string ConfigPath = "user://port_mp.cfg";
	const int MaxPlayers = 6;
	// Testing: with this file present, the next hosted lobby also lists that many fake players (UI preview only;
	// the file is deleted once used).
	const string PreviewFlag = "user://port_mp_preview";
	static readonly Regex Ipv4 = new(@"^\d{1,3}(\.\d{1,3}){3}$");

	static Node? _ui;
	static TaskCompletionSource<(string Kind, string Arg)>? _choice;
	static int _hostGeneration;
	// Join dialog lists: games found on the Wi-Fi (PortDiscovery) and paired phones hosting nearby (PortNearby).
	static List<PortDiscovery.Host> _lanHosts = new();
	static List<(ulong Id, string Name)> _nearbyHosts = new();
	static int _browseGeneration;
	const string NearbyPrefix = "nearby:";

	[ModuleInitializer]
	internal static void Init()
	{
		PortHooks.MpJoin = JoinAsync;
		PortHooks.OnENetHost = OnHost;
		PortHooks.NullPlayerName = PlayerName;
		PortHooks.RestSiteSeats = AddRestSiteSeats;
		PortHooks.TreasureRelicHolders = AddTreasureRelicHolders;
		PortHooks.AfterEssentialInit += EnableSixPlayers;
		PortHooks.AfterEssentialInit += PortKeepAlive.Install;
	}

	static void Log(string msg) => GD.Print("[MP] " + msg);

	static ulong LocalId => PortHooks.NullPlayerId != 0 ? PortHooks.NullPlayerId : 1;

	static string PlayerName(ulong id)
	{
		if (id == LocalId && PortNames.MyName is { } me) return me;
		return PortNames.Lookup(id) ?? PortNames.Fallback(id);
	}

	static ConfigFile Config()
	{
		var cfg = new ConfigFile();
		cfg.Load(ConfigPath);
		return cfg;
	}

	// Stable per-device id when joining (the host is always 1; the game's default client id 1000 would collide
	// when two port devices join the same host).
	static ulong ClientId()
	{
		var cfg = Config();
		long id = cfg.GetValue("mp", "client_id", 0L).AsInt64();
		if (id <= 1000)
		{
			id = Random.Shared.Next(1001, 1_000_000);
			cfg.SetValue("mp", "client_id", id);
			cfg.Save(ConfigPath);
		}
		return (ulong)id;
	}

	// ---- join ----

	static async Task JoinAsync(NJoinFriendScreen screen)
	{
		var cfg = Config();
		string ip = cfg.GetValue("mp", "last_ip", "").AsString();
		var recent = cfg.GetValue("mp", "recent_ips", new string[0]).AsStringArray();
		var (wifi, tailscale) = Addresses();
		PokeLocalNetwork(wifi); // brings up iOS's Local Network prompt while the IP is being typed
		string error = "";
		var ui = EnsureUi();
		_lanHosts = new();
		_nearbyHosts = new();
		ui.Call("set_hosts", new Godot.Collections.Array());
		PortDiscovery.Start(recent.Append(ip), hosts => Callable.From(() => ShowHosts(hosts)).CallDeferred());
		bool nearby = PortNearby.Supported;
		string nearbyName = "";
		int browse = ++_browseGeneration;
		ui.Call("set_nearby", nearby, PortNearby.PairedCount);
		if (nearby)
		{
			PortNearby.Browse(true);
			_ = PollNearbyHosts(browse);
		}
		nearby = false; // from here on: whether the chosen game is a nearby one
		try
		{
			while (true)
			{
				ui.Call("show_join", ip, error);
				var (kind, arg) = await NextChoice();
				if (kind != "join")
				{
					CloseUi();
					// Leave the (empty) join screen as if its back button was pressed.
					var back = screen.GetNodeOrNull<Control>("BackButton");
					back?.EmitSignal("Released", back);
					return;
				}
				string choice = arg.Trim();
				if (choice.StartsWith(NearbyPrefix, StringComparison.Ordinal))
				{
					(nearby, nearbyName, error) = await ConnectNearby(choice);
					if (nearby) break;
					continue;
				}
				ip = choice;
				if (Ipv4.IsMatch(ip) && IPAddress.TryParse(ip, out _)) break;
				error = "That isn't an IP address. It looks like 192.168.1.20.";
			}
		}
		finally
		{
			PortDiscovery.Stop();
			_browseGeneration++;
			PortNearby.Browse(false);
		}
		if (nearby)
		{
			ip = "127.0.0.1"; // the relay to the nearby host (src/ios/nearby_play.swift)
		}
		else
		{
			cfg.SetValue("mp", "last_ip", ip);
			cfg.SetValue("mp", "recent_ips", new[] { ip }.Concat(recent.Where(r => r != ip)).Take(6).ToArray());
			cfg.Save(ConfigPath);
		}
		CloseUi();
		ulong id = ClientId();
		PortHooks.NullPlayerId = id;
		Log(nearby ? $"joining {nearbyName} nearby over Wi-Fi Aware as player {id} ({PortNearby.Status})"
			: $"joining {ip}:{Port} as player {id} (this device: {wifi ?? "no Wi-Fi"}{(tailscale != null ? ", Tailscale " + tailscale : "")})");
		await PortNames.StartClient(ip, id);
		var previous = PortHooks.ClientService;
		var previousPeer = PortHooks.ClientPeer;
		var join = screen.JoinGameAsync(new ENetClientConnectionInitializer(id, ip, Port));
		if (nearby) _ = ExtendNearbyTimeout(previousPeer);
		// The join makes its client service before it first waits; keep the app running while that's connected.
		var tracked = PortHooks.ClientService;
		if (tracked != null && tracked != previous) PortKeepAlive.Track(() => tracked.IsConnected);
		await join;
		var joined = PortHooks.ClientService;
		if (joined != null && joined != previous && joined != tracked) PortKeepAlive.Track(() => joined.IsConnected);
		if (nearby) _ = CloseNearbyWhenDone(joined ?? tracked);
	}

	// ---- nearby (Wi-Fi Aware, src/native/Port/PortNearby.cs) ----

	static SignalAwaiter Wait(double seconds)
	{
		var tree = (SceneTree)Engine.GetMainLoop();
		return tree.ToSignal(tree.CreateTimer(seconds, true, false, true), SceneTreeTimer.SignalName.Timeout);
	}

	// Refreshes the nearby games in the join dialog while it's open.
	static async Task PollNearbyHosts(int generation)
	{
		while (generation == _browseGeneration)
		{
			var hosts = PortNearby.Hosts();
			if (!hosts.SequenceEqual(_nearbyHosts))
			{
				_nearbyHosts = hosts;
				RenderHosts();
			}
			if (_ui != null && GodotObject.IsInstanceValid(_ui)) _ui.Call("set_nearby", true, PortNearby.PairedCount);
			await Wait(0.5);
		}
	}

	// Opens the Wi-Fi Aware relay to a nearby host. Returns whether it's ready, the host's name, and an error to show.
	static async Task<(bool Ok, string Name, string Error)> ConnectNearby(string choice)
	{
		ulong.TryParse(choice.AsSpan(NearbyPrefix.Length), out ulong device);
		string name = _nearbyHosts.FirstOrDefault(h => h.Id == device).Name ?? "the other phone";
		EnsureUi().Call("show_note", $"Connecting to {name}…");
		PortNearby.Join(device);
		for (int i = 0; i < 100; i++) // 20 s
		{
			int state = PortNearby.JoinState;
			if (state == 2) return (true, name, "");
			if (state != 1) break;
			await Wait(0.2);
		}
		string why = PortNearby.Status;
		PortNearby.Leave();
		Log($"nearby: couldn't connect to {name} ({why})");
		return (false, name, $"Couldn't connect to {name}. Keep the phones close, check it's still hosting, and try again.");
	}

	// Gives the joining side the 20 s the host allows its peers before dropping them (the game leaves a join at
	// ENet's default of about 5 s), so a dropped Wi-Fi Aware link has time to reconnect (src/ios/nearby_play.swift).
	static async Task ExtendNearbyTimeout(ENetPacketPeer? previous)
	{
		for (int i = 0; i < 300; i++) // 30 s
		{
			var peer = PortHooks.ClientPeer;
			if (peer != null && peer != previous && GodotObject.IsInstanceValid(peer))
			{
				peer.SetTimeout(24, 20000, 20000); // ENetHost.DoClientHandshake's values
				Log("nearby: the game waits up to 20 s for the host after a drop");
				return;
			}
			await Wait(0.1);
		}
		Log("nearby: couldn't find the game's connection to lengthen its timeout");
	}

	static void LogNearbyEvents()
	{
		foreach (var e in PortNearby.DrainEvents()) Log("nearby: " + e);
	}

	// Closes the relay once the game has left the nearby host's session.
	static async Task CloseNearbyWhenDone(NetClientGameService? service)
	{
		while (PortNearby.JoinState == 2 && service != null && service.IsConnected)
		{
			LogNearbyEvents();
			await Wait(1);
		}
		LogNearbyEvents();
		Log($"nearby: left the host's game ({PortNearby.Status})");
		PortNearby.Leave();
	}

	// Offers this phone's game to paired phones nearby until it stops hosting.
	static async Task OfferNearby(NetHostGameService service, int generation)
	{
		PortNearby.Host(true);
		Log($"nearby: hosting for paired phones ({PortNearby.Status})");
		while (generation == _hostGeneration && service.IsConnected)
		{
			LogNearbyEvents();
			await Wait(1);
		}
		LogNearbyEvents();
		if (generation == _hostGeneration) PortNearby.Host(false); // a newer host keeps offering
		Log($"nearby: stopped hosting ({PortNearby.Status})");
	}

	// Join dialog list (main thread).
	static void ShowHosts(List<PortDiscovery.Host> hosts)
	{
		_lanHosts = hosts;
		RenderHosts();
	}

	static void RenderHosts()
	{
		if (_ui == null || !GodotObject.IsInstanceValid(_ui)) return;
		string mine = PortNames.GameVersion;
		var list = new Godot.Collections.Array();
		foreach (var (id, name) in _nearbyHosts)
			list.Add(new Godot.Collections.Dictionary
			{
				["ip"] = NearbyPrefix + id,
				["title"] = $"{name}, nearby",
				["detail"] = "Wi-Fi Aware: no Wi-Fi network needed",
				["joinable"] = true,
			});
		foreach (var h in _lanHosts)
		{
			bool sameVersion = h.Version == "" || mine == "" || h.Version == mine;
			string detail = !sameVersion ? $"different game version ({h.Version}, you have {mine})"
				: h.InRun ? "run in progress, can't join"
				: h.Players >= h.Max ? $"full ({h.Players} of {h.Max} players)"
				: $"{h.Players} of {h.Max} player{(h.Max == 1 ? "" : "s")} · {h.Ip}";
			list.Add(new Godot.Collections.Dictionary
			{
				["ip"] = h.Ip,
				["title"] = h.Name.Length > 0 ? $"{h.Name}'s game" : $"Game at {h.Ip}",
				["detail"] = detail,
				["joinable"] = sameVersion && !h.InRun && h.Players < h.Max,
			});
		}
		_ui.Call("set_hosts", list);
	}

	// ---- host ----

	static void OnHost(NetHostGameService service)
	{
		PortHooks.NullPlayerId = 0; // the ENet host is player 1, which is also the null platform's own id
		PortNames.StartHost(service);
		PortKeepAlive.Track(() => service.IsConnected);
		int generation = ++_hostGeneration;
		_ = HostBannerLoop(service, generation);
		if (PortNearby.Supported) _ = OfferNearby(service, generation);
	}

	static async Task HostBannerLoop(NetHostGameService service, int generation)
	{
		var tree = (SceneTree)Engine.GetMainLoop();
		await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame); // StartENetHost is still running
		var (wifi, tailscale) = Addresses();
		PokeLocalNetwork(wifi);
		var where = new List<string>();
		if (wifi != null) where.Add(wifi);
		if (tailscale != null) where.Add($"{tailscale} (Tailscale)");
		string address = where.Count > 0 ? string.Join(" or ", where) : "this device's IP address";
		bool nearby = PortNearby.Supported;
		if (nearby) address += " or nearby";
		Log($"hosting on {address}, port {Port}");
		// The lobby (character select) is part of the main menu; hide once the run starts or hosting stops.
		bool previewed = false;
		while (generation == _hostGeneration && service.IsConnected && NGame.Instance?.MainMenu != null)
		{
			int players = service.ConnectedPeers.Count + 1;
			int cap = PortHooks.LanMaxPlayers(4);
			EnsureUi().Call("show_banner", $"Hosting · others join at {address} · {players} of {cap} players here", nearby ? "Pair a phone" : "");
			if (!previewed) previewed = PreviewLobby(tree);
			await tree.ToSignal(tree.CreateTimer(1.0, true, false, true), SceneTreeTimer.SignalName.Timeout);
		}
		if (generation == _hostGeneration && _ui != null && GodotObject.IsInstanceValid(_ui)) _ui.Call("hide_banner");
	}

	// ---- six players ----
	// The game hosts at most 4. Raising the cap (PortHooks.LanPlayerCap, read where the game passed 4) needs:
	//  - LobbyPlayer.slotId: 2 bits on the wire; slots 4-5 carry the extra bit (patched Serialize/Deserialize),
	//  - rest site seats and treasure relic holders for players 5-6 (the scenes have four of each).
	// A PC can't join an iOS host (its Join is localhost-only), so only patched devices see slots 4-5.

	// Checks the patched LobbyPlayer encoding before allowing more than 4 players: slots 0-5 must round-trip and
	// slots 0-3 must produce exactly the game's original bytes.
	static void EnableSixPlayers()
	{
		try
		{
			var character = ModelDb.Character<Ironclad>();
			var writer = new PacketWriter { WarnOnGrow = false };
			var vanilla = new PacketWriter { WarnOnGrow = false };
			var reader = new PacketReader();
			for (int slot = 0; slot < MaxPlayers; slot++)
			{
				var p = new LobbyPlayer
				{
					id = 1001UL + (ulong)slot, slotId = slot, character = character, unlockState = new SerializableUnlockState(),
#if STS2_V0113
					maxStandardAscension = 3 * slot, maxBlitzAscension = slot, isRotatingDread = slot % 3 == 0,
#else
					maxMultiplayerAscensionUnlocked = 3 * slot,
#endif
#if STS2_V0111 || STS2_V0113
					isModded = slot % 3 == 1,
#endif
					isReady = slot % 2 == 1,
				};
				writer.Reset();
				p.Serialize(writer);
				byte[] bytes = writer.Buffer.AsSpan(0, writer.BytePosition).ToArray();
				reader.Reset(bytes);
				var q = new LobbyPlayer();
				q.Deserialize(reader);
#if STS2_V0113
				int pAsc = p.maxStandardAscension, qAsc = q.maxStandardAscension;
				bool same = q.maxBlitzAscension == p.maxBlitzAscension && q.isRotatingDread == p.isRotatingDread;
#else
				int pAsc = p.maxMultiplayerAscensionUnlocked, qAsc = q.maxMultiplayerAscensionUnlocked;
				bool same = true;
#endif
#if STS2_V0111 || STS2_V0113
				same &= q.isModded == p.isModded;
#endif
				if (q.id != p.id || q.slotId != p.slotId || qAsc != pAsc || !same || q.isReady != p.isReady || q.character != p.character)
					throw new Exception($"slot {slot} read back as slot {q.slotId}, ascension {qAsc}");
				if (slot < 4)
				{
					vanilla.Reset();
					vanilla.WriteULong(p.id);
					vanilla.WriteInt(p.slotId, 2);
					vanilla.WriteModel(p.character);
					vanilla.Write(p.unlockState);
#if STS2_V0113
					vanilla.WriteInt(p.maxStandardAscension, 8);
					vanilla.WriteInt(p.maxBlitzAscension, 8);
					vanilla.WriteBool(p.isRotatingDread);
#else
					vanilla.WriteInt(p.maxMultiplayerAscensionUnlocked);
#endif
#if STS2_V0111 || STS2_V0113
					vanilla.WriteBool(p.isModded);
#endif
					vanilla.WriteBool(p.isReady);
					if (!vanilla.Buffer.AsSpan(0, vanilla.BytePosition).SequenceEqual(bytes))
						throw new Exception($"slot {slot} no longer matches the game's own encoding");
				}
			}
			PortHooks.LanPlayerCap = MaxPlayers;
			Log($"hosting allows up to {MaxPlayers} players (lobby encoding checked)");
		}
		catch (Exception e)
		{
			PortHooks.LanPlayerCap = 0;
			Log("hosting stays at 4 players: lobby encoding check failed: " + e.Message);
		}
	}

	// Rest site: two seats on each log around the fire; players 5 and 6 sit on the grass just beyond the logs
	// (BgContainer coordinates, like the scene's Character_1..4 at (625,642) (1239,649) (750,585) (1092,583)).
	static readonly Vector2[] ExtraSeats = { new(445, 712), new(1420, 716) };

	static void AddRestSiteSeats(NRestSiteRoom room, List<Control> seats)
	{
		var template = seats[^1];
		var parent = template.GetParent();
		for (int i = seats.Count; i < MaxPlayers && i - 4 < ExtraSeats.Length; i++)
		{
			var seat = (Control)template.Duplicate();
			seat.Name = $"Character_{i + 1}";
			var at = ExtraSeats[i - 4];
			seat.OffsetLeft = seat.OffsetRight = at.X;
			seat.OffsetTop = seat.OffsetBottom = at.Y;
			parent.AddChild(seat); // last = drawn in front, as they're nearer than the log seats
			seats.Add(seat);
		}
	}

	// Treasure: one relic per player on holders around the chest. The scene's four (136 px) fill a diamond:
	// top-left and bottom-right of the centre, far left, far right. Players 5 and 6 get the two free centre corners.
	static readonly Vector2[] ExtraHolders = { new(-148, 44), new(12, -180) };
	const string HolderScene = "res://scenes/ui/treasure_relic_holder.tscn";

	static void AddTreasureRelicHolders(Control container)
	{
		if (container.GetNodeOrNull("MultiplayerRelicHolder4") == null || container.HasNode("MultiplayerRelicHolder5")) return;
		var scene = GD.Load<PackedScene>(HolderScene);
		for (int i = 0; i < ExtraHolders.Length; i++)
		{
			var holder = scene.Instantiate<Control>();
			holder.Name = $"MultiplayerRelicHolder{5 + i}";
			holder.Visible = false;
			holder.SetAnchorsPreset(Control.LayoutPreset.Center);
			holder.GrowHorizontal = holder.GrowVertical = Control.GrowDirection.Both;
			var at = ExtraHolders[i];
			holder.OffsetLeft = at.X;
			holder.OffsetTop = at.Y;
			holder.OffsetRight = at.X + 136;
			holder.OffsetBottom = at.Y + 136;
			container.AddChild(holder); // after holders 1-4: the game numbers holders in child order
		}
	}

	// UI preview: adds fake players to a hosted lobby's player list so a full lobby can be checked on one device.
	static bool PreviewLobby(SceneTree tree)
	{
		if (!Godot.FileAccess.FileExists(PreviewFlag)) return true;
		var screen = tree.Root.FindChildren("*", "", true, false)
			.OfType<NCharacterSelectScreen>().FirstOrDefault(s => s.IsVisibleInTree());
		if (screen == null) return false;
		var list = screen.Get("_remotePlayerContainer").As<NRemoteLobbyPlayerContainer>();
		if (list == null) return false;
		int fakes = Math.Min(Godot.FileAccess.GetFileAsString(PreviewFlag).Trim().ToInt(), MaxPlayers - 1);
		DirAccess.RemoveAbsolute(ProjectSettings.GlobalizePath(PreviewFlag)); // one-shot
		for (int i = 0; i < fakes; i++)
			list.OnPlayerConnected(new LobbyPlayer
			{
				id = 900001UL + (ulong)i, slotId = i + 1, character = ModelDb.Character<Ironclad>(),
				unlockState = new SerializableUnlockState(),
			});
		Log($"lobby preview: added {Math.Max(fakes, 0)} fake player(s)");
		return true;
	}

	// ---- network helpers ----

	// Wi-Fi (en0) and Tailscale (utun, 100.64.0.0/10) IPv4 addresses.
	static (string? Wifi, string? Tailscale) Addresses()
	{
		string? wifi = null, tailscale = null;
		foreach (var iface in IP.GetLocalInterfaces())
		{
			string name = iface["name"].AsString();
			foreach (var v in iface["addresses"].AsGodotArray())
			{
				string a = v.AsString();
				if (!IPAddress.TryParse(a, out var addr) || addr.AddressFamily != AddressFamily.InterNetwork) continue;
				var b = addr.GetAddressBytes();
				if (name == "en0" && b[0] != 169) wifi ??= a;
				else if (name.StartsWith("utun") && b[0] == 100 && b[1] >= 64 && b[1] < 128) tailscale ??= a;
			}
		}
		return (wifi, tailscale);
	}

	// iOS asks for Local Network access on the first LAN packet; send a harmless one (UDP discard port on
	// the router) so the prompt appears up front instead of dropping the first connection attempt.
	static void PokeLocalNetwork(string? wifi)
	{
		if (wifi == null) return;
		try
		{
			var parts = wifi.Split('.');
			var udp = new PacketPeerUdp();
			udp.SetDestAddress($"{parts[0]}.{parts[1]}.{parts[2]}.1", 9);
			udp.PutPacket(new byte[] { 0 });
			udp.Close();
		}
		catch (Exception e) { Log("local network probe failed: " + e.Message); }
	}

	// ---- UI (res://port/mp_ui.gd) ----

	static Node EnsureUi()
	{
		if (_ui != null && GodotObject.IsInstanceValid(_ui)) return _ui;
		var script = GD.Load<GDScript>("res://port/mp_ui.gd");
		_ui = (Node)script.New().AsGodotObject();
		_ui.Connect("join_submitted", Callable.From<string>(ip => _choice?.TrySetResult(("join", ip))));
		_ui.Connect("cancelled", Callable.From(() => _choice?.TrySetResult(("cancel", ""))));
		_ui.Connect("pair_requested", Callable.From(PortNearby.Pair));
		_ui.Connect("banner_action", Callable.From(PortNearby.Pair)); // the host banner's only button
		((SceneTree)Engine.GetMainLoop()).Root.CallDeferred(Node.MethodName.AddChild, _ui);
		return _ui;
	}

	static Task<(string Kind, string Arg)> NextChoice()
	{
		_choice = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
		return _choice.Task;
	}

	static void CloseUi()
	{
		if (_ui != null && GodotObject.IsInstanceValid(_ui)) _ui.Call("close_join");
	}
}
