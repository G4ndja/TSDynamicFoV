using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using TSDynamicFoV.TaleSpire;

namespace TSDynamicFoV.Net
{
    internal sealed class PresetPhotonSync : IDisposable
    {
        // CharacterSheet5e owns 177. FoV has a separate code, signature and protocol version.
        private const byte EventCode = 178;
        private readonly PresetSession _session;
        private readonly ManualLogSource _log;
        private RoomChannel _channel;
        private float _retryAt;

        public PresetPhotonSync(PresetSession session, ManualLogSource log)
        {
            _session = session;
            _log = log;
        }

        public void Tick(float now)
        {
            if (now < _retryAt) return;
            try
            {
                if (PhotonConnectionManager.HasInstance && BoardSessionManager.HasInstance &&
                    BoardSessionManager.InBoard && BoardSessionManager.HasBoardAndIsInNominalState)
                    TickReadyRoom(now);
                else if (_channel != null)
                    Dispose();
            }
            catch (Exception ex)
            {
                // The game can tear down the room between its ready check and the PUN call.
                _retryAt = now + 3f;
                _log.LogWarning("Preset sync will reconnect: " + ex.Message);
                Dispose();
            }
        }

        // Keep PhotonNetwork's static constructor out of BepInEx startup and login.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TickReadyRoom(float now)
        {
            if (!PhotonNetwork.inRoom || PhotonNetwork.player == null)
            {
                if (_channel != null) Dispose();
                return;
            }
            if (!BoardSessionManager.CurrentBoardInfo.IsValid)
            {
                if (_channel != null) Dispose();
                return;
            }
            _channel ??= new RoomChannel(_session, _log);
            _channel.Tick(now, (Guid)BoardSessionManager.CurrentBoardInfo.Id.Value, PhotonNetwork.player.ID);
        }

        public void Dispose()
        {
            try { _channel?.Dispose(); }
            finally
            {
                _channel = null;
                _session.SetRoom(Guid.Empty, 0, false, null, null);
            }
        }

        private sealed class RoomChannel : IDisposable
        {
            private readonly PresetSession _session;
            private readonly ManualLogSource _log;
            private readonly Queue<(int sender, byte[] data)> _inbox = new Queue<(int, byte[])>();
            private readonly HashSet<int> _gmActors = new HashSet<int>();
            private readonly HashSet<int> _roomActors = new HashSet<int>();
            private readonly int[] _singleTarget = new int[1];
            private readonly RaiseEventOptions _broadcastOptions = new RaiseEventOptions
            {
                CachingOption = EventCaching.DoNotCache,
                Receivers = ReceiverGroup.Others
            };
            private readonly RaiseEventOptions _targetOptions = new RaiseEventOptions
            {
                CachingOption = EventCaching.DoNotCache
            };
            private readonly Func<int, byte[], bool> _send;
            private float _nextRosterCheck;
            private Guid _board;
            private int _localActor;
            private bool _localGm;

            public RoomChannel(PresetSession session, ManualLogSource log)
            {
                _session = session;
                _log = log;
                _send = Send;
                _targetOptions.TargetActors = _singleTarget;
                PhotonNetwork.OnEventCall += OnEvent;
            }

            private void OnEvent(byte code, object content, int sender)
            {
                if (code != EventCode || sender <= 0 || !(content is byte[] bytes) || bytes.Length > PresetPacket.MaxBytes)
                    return;
                lock (_inbox)
                {
                    if (_inbox.Count == 64) _inbox.Dequeue();
                    _inbox.Enqueue((sender, bytes));
                }
            }

            public void Tick(float now, Guid board, int localActor)
            {
                bool gm = TaleSpireVisionBridge.IsLocalUserGm();
                bool incoming = false;
                bool hasUnknownSender = false;
                lock (_inbox)
                {
                    if (_inbox.Count > 0)
                    {
                        incoming = true;
                        foreach (var queued in _inbox)
                        {
                            if (!_roomActors.Contains(queued.sender) || !_gmActors.Contains(queued.sender))
                            {
                                hasUnknownSender = true;
                                break;
                            }
                        }
                    }
                }

                if (hasUnknownSender || _board != board || _localActor != localActor || _localGm != gm || now >= _nextRosterCheck)
                {
                    _board = board;
                    _localActor = localActor;
                    _localGm = gm;
                    _nextRosterCheck = now + 0.5f;
                    _gmActors.Clear();
                    _roomActors.Clear();
                    if (localActor > 0)
                    {
                        _roomActors.Add(localActor);
                        if (gm) _gmActors.Add(localActor);
                    }

                    var photonToClient = BoardSessionManager.PhotonIdToClientGuid;
                    var clientsModes = BoardSessionManager.ClientsModes;
                    var clientsPlayers = BoardSessionManager.ClientsPlayerGuids;
                    var others = PhotonNetwork.otherPlayers;
                    if (others != null)
                    {
                        for (int i = 0; i < others.Length; i++)
                        {
                            var player = others[i];
                            if (player == null || player.IsInactive || player.ID <= 0) continue;
                            _roomActors.Add(player.ID);
                            if (photonToClient == null || !photonToClient.TryGetValue(player.ID, out var client))
                                continue;

                            bool isRemoteGm = clientsModes != null &&
                                clientsModes.TryGetValue(client, out var mode) &&
                                mode == ClientMode.GameMaster;
                            if (!isRemoteGm && clientsPlayers != null &&
                                clientsPlayers.TryGetValue(client, out var playerId) &&
                                CampaignSessionManager.HasInstance)
                            {
                                isRemoteGm = CampaignSessionManager.AreAnyOfPlayersClientsInGmMode(playerId);
                            }

                            if (isRemoteGm)
                                _gmActors.Add(player.ID);
                        }
                    }
                    _session.SetRoom(board, localActor, gm, _gmActors, _roomActors);
                }
                if (incoming)
                {
                    for (int i = 0; i < 64; ++i)
                    {
                        (int sender, byte[] data) packet;
                        lock (_inbox)
                        {
                            if (_inbox.Count == 0) break;
                            packet = _inbox.Dequeue();
                        }
                        _session.Receive(packet.sender, packet.data);
                    }
                }
                _session.Tick(now, _send);
            }

            private bool Send(int actor, byte[] data)
            {
                RaiseEventOptions options;
                if (actor > 0)
                {
                    _singleTarget[0] = actor;
                    options = _targetOptions;
                }
                else
                {
                    options = _broadcastOptions;
                }
                try { return PhotonNetwork.RaiseEvent(EventCode, data, true, options); }
                catch (Exception e)
                {
                    _log.LogDebug("Preset delivery deferred: " + e.Message);
                    return false;
                }
            }

            public void Dispose()
            {
                PhotonNetwork.OnEventCall -= OnEvent;
                lock (_inbox) _inbox.Clear();
            }
        }
    }
}
