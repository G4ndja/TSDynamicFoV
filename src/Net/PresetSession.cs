using System;
using TSDynamicFoV.Presets;

namespace TSDynamicFoV.Net
{
    // Session data lives in memory. Only edits to Local are eligible for disk persistence.
    internal sealed class PresetSession
    {
        private Guid _board;
        private int _localActor;
        private int _authority;
        private uint _revision = 1;
        private uint _receivedRevision;
        private PresetLibrary _remote;
        private bool _publish;
        private float _nextSend;
        private float _requestInterval;

        public PresetLibrary Local { get; private set; }
        public PresetLibrary Current => _remote ?? Local;
        public bool IsPublisher => _authority > 0 && _authority == _localActor;
        public bool Following => _authority > 0 && _authority != _localActor;
        public bool HasRemote => _remote != null;
        public PresetSession(PresetLibrary local) => Local = local;

        public void SetRoom(Guid board, int localActor, int authority)
        {
            if (_board == board && _localActor == localActor && _authority == authority) return;
            _board = board;
            _localActor = localActor;
            _authority = authority;
            _remote = null;
            _receivedRevision = 0;
            _publish = IsPublisher;
            _nextSend = 0;
            _requestInterval = 2f;
        }

        public bool Edit(PresetLibrary local)
        {
            if (HasRemote || local == null || ReferenceEquals(Local, local)) return false;
            Local = local;
            ++_revision;
            _publish = IsPublisher;
            return true;
        }

        public void Receive(int sender, byte[] bytes)
        {
            if (_board == Guid.Empty || sender <= 0 || sender == _localActor) return;
            if (IsPublisher)
            {
                if (PresetPacket.TryRead(bytes, _board, false, out _, out _)) _publish = true;
                return;
            }
            if (!Following || sender != _authority) return;
            if (PresetPacket.TryRead(bytes, _board, true, out uint revision, out var library) && revision > _receivedRevision)
            {
                _remote = library;
                _receivedRevision = revision;
            }
        }

        public void Tick(float now, Func<int, byte[], bool> send)
        {
            if (_authority == 0 || now < _nextSend) return;
            if (IsPublisher && _publish)
            {
                _nextSend = now + 0.15f;
                _publish = !send(0, PresetPacket.Encode(_board, _revision, Local));
            }
            else if (Following && _remote == null)
            {
                _nextSend = now + _requestInterval;
                _requestInterval = Math.Min(12f, _requestInterval * 2);
                send(_authority, PresetPacket.Encode(_board, 0, null));
            }
        }
    }
}
