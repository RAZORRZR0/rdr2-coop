// RunServer=Yes: this game runs the co-op server (Net/Relay.cs) and, with
// UPnP=Yes, asks the router to open its port so friends can join over the
// internet; with Public=Yes it also lists the room in the online server
// browser. Router and list talk happen on a background thread; the game picks
// up what to tell the player with TakeNote() from its tick.
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using RDR2Coop.Net;

namespace RDR2Coop.Mod
{
    sealed class BuiltInServer : IDisposable
    {
        const int RenewMs = 30 * 60 * 1000, AnnounceMs = 60 * 1000, StunMs = 20 * 1000;   // STUN: under CGNATs' ~30 s UDP timeout

        readonly RelayHost _host;
        readonly int _port;
        readonly string _roomName, _listServer;   // _listServer null: not listed online
        readonly string _share;   // ShareAddress=: a tunnel's address (Playit), handed to friends
        readonly string _password;
        readonly ManualResetEvent _stop = new ManualResetEvent(false);
        volatile Upnp _upnp;
        readonly HostRendezvous _rendezvous;   // joining without port forwarding
        volatile string _note;
        string _unreachable;   // the router can't be reached from outside: Playit/Tailscale advice

        public string Status { get; private set; }
        public string ListedAs { get; private set; }   // our address in the online list, once listed
        public int Port => _port;

        BuiltInServer(RelayHost host, int port, bool upnp, string roomName, string listServer, string share, string password, string rendezvous)
        {
            _host = host;
            _password = password;
            if (!string.IsNullOrEmpty(rendezvous))
            {
                _rendezvous = new HostRendezvous(rendezvous, port, host.SendRaw, CoopScript.Log);
                host.Intercept = _rendezvous.OnDatagram;
            }
            _port = port;
            _roomName = roomName;
            _listServer = listServer;
            _share = share;
            Status = $"server '{roomName}' on UDP {port}";
            if (!upnp) Note(_rendezvous != null ? $"Co-op server running (UDP {port}): friends join over the internet without port forwarding." : $"Co-op server running (UDP {port}). UPnP is off: forward UDP {port} to this PC, or use Playit or Tailscale, for friends over the internet.");
            new Thread(() => Background(upnp)) { IsBackground = true, Name = "RDR2Coop.ServerNet" }.Start();   // always: it also learns our address for hole punching
            new Thread(() => Punch.Listen(() => _host.Public is IPEndPoint p ? Punch.Topic(p, _password) : null, _host.PunchTo, _stop, l => CoopScript.Log(l)))
                { IsBackground = true, Name = "RDR2Coop.Punch" }.Start();
        }

        /// <summary>The addresses friends can join over the internet ("friends join ..."), or null when there's none.
        /// Tailscale is looked up each time: it can come up after the game started.</summary>
        public string FriendsJoin()
        {
            var u = _upnp;
            var list = JoinAddress.ForFriends(_share, JoinAddress.LocalTailscale(), u != null && !Shared(u.PublicIp) ? u.PublicIp : null, _port);
            if (DirectAddress() is string d && !list.Exists(a => a.EndsWith(d))) list.Add("direct (no Playit needed): " + d);
            return list.Count == 0 ? null : "friends join " + string.Join(" or ", list);
        }

        /// <summary>Our game port's internet address from STUN: friends join it by hole punching. Null until known.</summary>
        string DirectAddress() => _host.Public is IPEndPoint p ? JoinAddress.Format(p.Address.ToString(), p.Port) : null;

        // null (and a note saying why) when it can't run.
        public static BuiltInServer Start(int port, string password, bool upnp, string roomName, string listServer, string share, string rendezvous, out string why)
        {
            why = null;
            if (string.IsNullOrEmpty(password)) { why = "Co-op: set a Password in RDR2Coop.ini to run the server"; return null; }
            try { return new BuiltInServer(new RelayHost(port, password, l => CoopScript.Log("server: " + l), roomName), port, upnp, roomName, listServer, share, password, rendezvous); }
            catch (SocketException e)
            {
                why = $"Co-op: can't run the server, UDP {port} is in use ({e.SocketErrorCode}); joining whatever runs there";
                return null;
            }
        }

        public string TakeNote() => Interlocked.Exchange(ref _note, null);

        void Note(string text)
        {
            CoopScript.Log(text);
            _note = text;
        }

        void Background(bool upnp)
        {
            try
            {
                if (upnp) OpenPort();
                for (int i = 0; i < 6 && _host.Public == null; i++) { _host.AskPublic(); _stop.WaitOne(500); }
                if (_host.Public == null && _unreachable != null) Note(_unreachable);
                else if (_host.Public != null) CoopScript.Log("hole punching: our port is " + _host.Public + " on the internet");
                string friends = FriendsJoin();
                if (friends != null && (_upnp == null || Shared(_upnp.PublicIp) || _share.Length > 0)) Note("Co-op server running: " + friends);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                long nextRenew = clock.ElapsedMilliseconds + RenewMs, nextAnnounce = 0;
                string lastError = "";
                do
                {
                    _host.AskPublic();
                    bool joinable = _rendezvous != null || !(_upnp != null && Shared(_upnp.PublicIp));   // a shared (CGNAT) address is joined through the rendezvous only
                    if (_listServer != null && joinable && clock.ElapsedMilliseconds >= nextAnnounce)
                    {
                        string ipv4 = _rendezvous?.Mapped?.Address.ToString() ?? (Upnp.KnownAddress(_upnp?.PublicIp) ? _upnp.PublicIp : null);   // the public one (never 0.0.0.0), for a host reaching the list over IPv6
                        string err = RoomList.Announce(_listServer, _roomName, _port, _host.PlayerCount, 4, ipv4, out string listedAs);
                        if (listedAs != null) ListedAs = listedAs;
                        if (err != null && err != lastError) Note("Co-op: your room couldn't be listed online: " + err);
                        else if (err == null && lastError != null) CoopScript.Log("listed online as '" + _roomName + "'");
                        lastError = err;
                        nextAnnounce = clock.ElapsedMilliseconds + AnnounceMs;
                    }
                    if (_upnp != null && clock.ElapsedMilliseconds >= nextRenew) { _upnp.Open(_port); nextRenew = clock.ElapsedMilliseconds + RenewMs; }   // keep the lease alive
                }
                while (!_stop.WaitOne(StunMs));
            }
            catch (Exception e) { CoopScript.Log("server network: " + e.Message); }
        }

        void OpenPort()
        {
            var u = Upnp.Find();
            CoopScript.Log(Upnp.LastSearch);
            if (u == null)
            {
                Status += ", no UPnP router";
                Note(_rendezvous != null ? "Co-op server running: friends join over the internet without port forwarding (no UPnP router answered, so the mod connects them)."
                    : $"Co-op server running. No UPnP router answered: forward UDP {_port} to this PC, or use Playit or Tailscale, for friends over the internet (same network: they use this PC's address).");
                return;
            }
            string err = u.Open(_port);
            if (err != null)
            {
                Status += ", UPnP refused";
                Note(_rendezvous != null ? $"Co-op server running: friends join over the internet without port forwarding (the router refused UPnP: {err})."
                    : $"Co-op server running. The router refused to open UDP {_port} ({err}): forward it to {u.LocalIp} by hand, or use Playit or Tailscale.");
                return;
            }
            _upnp = u;
            if (!Upnp.KnownAddress(u.PublicIp))
            {
                Status += ", port open, internet address unknown";
                CoopScript.Log($"UPnP: UDP {_port} open on the router, but it gave no internet address ('{u.PublicIp}')");
                if (_rendezvous != null) Note("Co-op server running: friends join over the internet without port forwarding (your router didn't say its internet address).");
                else _unreachable = $"Co-op server running, UDP {_port} open, but the router didn't say your internet address (often a second router in front of it): friends join your internet address port {_port}, or use Playit or Tailscale.";   // said only if hole punching finds no address either (Background)
            }
            else if (Shared(u.PublicIp))
            {
                Status += $", router behind CGNAT ({u.PublicIp})";
                if (_rendezvous != null) Note("Co-op server running: your provider shares your internet address (CGNAT), so friends join through the mod's connection help (no port forwarding).");
                else _unreachable = JoinAddress.UnreachableNote(u.PublicIp);   // said only if hole punching finds no address either (Background)
            }
            else
            {
                Status += ", port open";
                Note($"Co-op server open to the internet: friends join {u.PublicIp} port {_port}");
            }
        }

        static bool Shared(string ip) => JoinAddress.RouterReach(ip) != JoinAddress.Reach.Public;   // friends can't reach it from outside

        public void Dispose()
        {
            _stop.Set();
            _rendezvous?.Dispose();
            _host.Dispose();
            try { _upnp?.Close(_port); } catch (Exception) { }
            if (_listServer != null) RoomList.Remove(_listServer, _port);
        }
    }
}
