using UnityEngine;
using NetSync;

namespace NetSync.Samples
{
    public sealed partial class PlayerNet : NetworkBehaviour
    {
        [SyncVar(hook = nameof(OnHpChanged))]
        public int Hp = 100;

        [SyncVar]
        public string Name = "player";

        [SyncVar]
        public readonly NetList<int> Items = new NetList<int>();

        private int _pendingHits;

        public override void OnStartServer()
        {
            Debug.Log($"[PlayerNet] server ready netId={NetId}");
        }

        public override void OnStartClient()
        {
            Debug.Log($"[PlayerNet] client ready netId={NetId} hp={Hp}");
        }

        private void OnHpChanged(int oldValue, int newValue)
        {
            Debug.Log($"[PlayerNet] hp {oldValue} -> {newValue}");
        }

        [Command(requiresAuthority = false)]
        public void CmdHit(int amount, NetConnection sender = null)
        {
            Hp -= amount;
            SendClientRpc(nameof(RpcHit), Hp, sender != null ? sender.Id : -1);
        }

        [ClientRpc]
        private void RpcHit(int hp, int byConnection)
        {
            Debug.Log($"[PlayerNet] hit by conn={byConnection}, hp={hp}");
        }

        [TargetRpc]
        public void TargetWelcome(string message, NetConnection target = null)
        {
            Debug.Log($"[PlayerNet] {message}");
        }

        private void Update()
        {
            if (!IsClient || !IsClientReady) return;
            if (!Input.GetKeyDown(KeyCode.Space)) return;
            SendCommand(nameof(CmdHit), 10);
        }
    }
}
