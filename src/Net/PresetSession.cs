using System;
using System.Collections.Generic;
using TSDynamicFoV.Presets;

namespace TSDynamicFoV.Net
{
    // Session data lives in memory. Only edits to Local are eligible for disk persistence.
    internal sealed class PresetSession
    {
        private const int MaxUnansweredRequests = 6;

        private readonly HashSet<int> _gmActors = new HashSet<int>();
        private readonly HashSet<int> _roomActors = new HashSet<int>();
        private Guid _board;
        private int _localActor;
        private bool _localGm;
        private int _confirmedRemotePublisher;
        private uint _revision = 1;
        private uint _receivedRevision;
        private PresetLibrary _remote;
        private bool _publish;
        private bool _deferInitialPublish;
        private float _nextSend;
        private float _nextProbeLowerGm;
        private float _requestInterval = 2f;
        private int _unansweredRequests;
        private int _lowerGmProbes;

        public PresetLibrary Local { get; private set; }
        public PresetLibrary Current => _remote ?? Local;
        public bool IsPublisher => _board != Guid.Empty && _localActor > 0 && _localGm && _confirmedRemotePublisher == 0;
        public bool Following => _board != Guid.Empty && _localActor > 0 &&
            (!_localGm ? (_gmActors.Count > 0 || _confirmedRemotePublisher != 0) : _confirmedRemotePublisher != 0);
        public bool HasRemote => _remote != null;

        public PresetSession(PresetLibrary local) => Local = local;

        public void SetRoom(Guid board, int localActor, int authority)
        {
            if (board == Guid.Empty || localActor <= 0)
            {
                SetRoom(Guid.Empty, 0, false, null, null);
                return;
            }

            bool localGm = authority > 0 && authority == localActor;
            int[] gmActors = authority > 0 ? new[] { authority } : Array.Empty<int>();
            int[] roomActors = authority > 0 && authority != localActor
                ? new[] { localActor, authority }
                : new[] { localActor };
            SetRoom(board, localActor, localGm, gmActors, roomActors);
        }

        public void SetRoom(
            Guid board,
            int localActor,
            bool localGm,
            IReadOnlyCollection<int> gmActors,
            IReadOnlyCollection<int> roomActors = null)
        {
            bool boardOrActorChanged = _board != board || _localActor != localActor || board == Guid.Empty || localActor <= 0;
            bool wasPublisher = IsPublisher;
            bool wasFollowing = Following;
            int prevPublisher = _confirmedRemotePublisher;
            bool gmSetChanged = !SamePositiveSet(_gmActors, gmActors);

            _gmActors.Clear();
            if (board != Guid.Empty && localActor > 0 && gmActors != null)
            {
                foreach (int actor in gmActors)
                {
                    if (actor > 0)
                        _gmActors.Add(actor);
                }
            }

            _roomActors.Clear();
            if (board != Guid.Empty && localActor > 0)
            {
                _roomActors.Add(localActor);
                if (roomActors != null)
                {
                    foreach (int actor in roomActors)
                    {
                        if (actor > 0)
                            _roomActors.Add(actor);
                    }
                }
                foreach (int actor in _gmActors)
                    _roomActors.Add(actor);
            }

            bool keepSoloGmPreview = !boardOrActorChanged &&
                                     !localGm &&
                                     _confirmedRemotePublisher > 0 &&
                                     _gmActors.Count == 0 &&
                                     _roomActors.Contains(_confirmedRemotePublisher) &&
                                     _remote != null;

            if (boardOrActorChanged || (_confirmedRemotePublisher != 0 && !keepSoloGmPreview &&
                (!_gmActors.Contains(_confirmedRemotePublisher) || (localGm && localActor < _confirmedRemotePublisher))))
            {
                _confirmedRemotePublisher = 0;
            }

            _board = boardOrActorChanged && (board == Guid.Empty || localActor <= 0) ? Guid.Empty : board;
            _localActor = _board == Guid.Empty ? 0 : localActor;
            _localGm = _board != Guid.Empty && localGm;

            if (gmSetChanged)
            {
                if (!IsPublisher && _remote == null)
                    _nextSend = 0f;
                _unansweredRequests = 0;
                _requestInterval = 2f;
                _lowerGmProbes = 0;
                _nextProbeLowerGm = 0f;
            }

            bool roleChanged = boardOrActorChanged ||
                               wasPublisher != IsPublisher ||
                               prevPublisher != _confirmedRemotePublisher ||
                               wasFollowing != Following;
            if (!roleChanged)
                return;

            if (IsPublisher)
            {
                _remote = null;
                _receivedRevision = 0;
                // Bump revision when re-entering publisher role on an active board so players holding
                // an earlier snapshot from before Player-Mode preview accept any local preset change.
                if (!boardOrActorChanged)
                    ++_revision;
                _publish = true;
                _deferInitialPublish = HasLowerIdRemoteGm(out _);
                _nextSend = 0f;
                _lowerGmProbes = 0;
                _nextProbeLowerGm = 0f;
            }
            else if (!keepSoloGmPreview)
            {
                _remote = null;
                _receivedRevision = 0;
                _publish = false;
                _deferInitialPublish = false;
                _nextSend = 0f;
                _requestInterval = 2f;
                _unansweredRequests = 0;
            }
        }

        private static bool SamePositiveSet(HashSet<int> current, IReadOnlyCollection<int> incoming)
        {
            if (incoming == null)
                return current.Count == 0;

            int count = 0;
            foreach (int actor in incoming)
            {
                if (actor <= 0)
                    continue;
                if (!current.Contains(actor))
                    return false;
                count++;
            }
            return count == current.Count;
        }

        public bool Edit(PresetLibrary local)
        {
            if (HasRemote || local == null || ReferenceEquals(Local, local))
                return false;
            Local = local;
            ++_revision;
            _publish = IsPublisher;
            return true;
        }

        public void Receive(int sender, byte[] bytes)
        {
            if (_board == Guid.Empty || sender <= 0 || sender == _localActor)
                return;

            // Requests from players or co-GMs trigger a snapshot broadcast from the active publisher.
            if (PresetPacket.TryRead(bytes, _board, false, out _, out _))
            {
                if (IsPublisher)
                    _publish = true;
                return;
            }

            if (!_gmActors.Contains(sender))
                return;
            if (_localGm && sender > _localActor)
                return;
            if (_confirmedRemotePublisher != 0 && _gmActors.Contains(_confirmedRemotePublisher) && sender > _confirmedRemotePublisher)
                return;

            if (!PresetPacket.TryRead(bytes, _board, true, out uint revision, out var library))
                return;

            bool publisherSwitched = _confirmedRemotePublisher != sender;
            if (!publisherSwitched && revision <= _receivedRevision)
                return;

            _confirmedRemotePublisher = sender;
            _remote = library;
            _receivedRevision = revision;
            _publish = false;
            _unansweredRequests = 0;
        }

        public void Tick(float now, Func<int, byte[], bool> send)
        {
            if (_board == Guid.Empty || _localActor <= 0)
                return;

            if (IsPublisher)
            {
                if (HasLowerIdRemoteGm(out int lowerGmTarget) && _lowerGmProbes < 3 && now >= _nextProbeLowerGm)
                {
                    _nextProbeLowerGm = now + 3f;
                    if (send(lowerGmTarget, PresetPacket.Encode(_board, 0, null)))
                        _lowerGmProbes++;
                }

                // Give a lower-ID modded co-GM one probe RTT to reply before broadcasting
                // our own snapshot, avoiding a conflicting flash on joining players.
                if (_deferInitialPublish)
                {
                    _deferInitialPublish = false;
                    _nextSend = now + 0.35f;
                    return;
                }

                if (_publish && now >= _nextSend)
                {
                    _nextSend = now + 0.15f;
                    _publish = !send(0, PresetPacket.Encode(_board, _revision, Local));
                }
                return;
            }

            if (Following && _remote == null && _gmActors.Count > 0 &&
                _unansweredRequests < MaxUnansweredRequests && now >= _nextSend)
            {
                int target = GetRequestTarget();
                if (target >= 0)
                {
                    _nextSend = now + _requestInterval;
                    _requestInterval = Math.Min(12f, _requestInterval * 2f);
                    // A rejected send never reached the GM. Preserve backoff, but do
                    // not spend the limited unanswered-request budget on a local failure.
                    if (send(target, PresetPacket.Encode(_board, 0, null)))
                        _unansweredRequests++;
                }
            }
        }

        private bool HasLowerIdRemoteGm(out int target)
        {
            target = -1;
            int count = 0;
            foreach (int gm in _gmActors)
            {
                if (gm > 0 && gm < _localActor)
                {
                    target = gm;
                    count++;
                }
            }
            if (count > 1)
                target = 0;
            return count > 0;
        }

        private int GetRequestTarget()
        {
            if (_confirmedRemotePublisher > 0 && _gmActors.Contains(_confirmedRemotePublisher))
                return _confirmedRemotePublisher;

            int singleGm = -1;
            int count = 0;
            foreach (int gm in _gmActors)
            {
                if (gm == _localActor)
                    continue;
                singleGm = gm;
                count++;
            }
            if (count == 0)
                return -1;
            return count == 1 ? singleGm : 0;
        }
    }
}
