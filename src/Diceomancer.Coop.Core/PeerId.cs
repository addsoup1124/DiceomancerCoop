using System;

namespace Diceomancer.Coop
{
    /// <summary>单个玩家在房间里的身份。0 固定为主机。</summary>
    public readonly struct PeerId : IEquatable<PeerId>, IComparable<PeerId>
    {
        public static readonly PeerId Host = new PeerId(0);
        public static readonly PeerId None = new PeerId(-1);

        public readonly int Value;

        public PeerId(int value) { Value = value; }

        public bool IsValid => Value >= 0;
        public bool IsHost => Value == 0;
        public bool IsNone => Value < 0;

        public bool Equals(PeerId other) => Value == other.Value;
        public override bool Equals(object obj) => obj is PeerId p && Equals(p);
        public override int GetHashCode() => Value;
        public int CompareTo(PeerId other) => Value.CompareTo(other.Value);
        public override string ToString() => IsNone ? "None" : (IsHost ? "P0(host)" : "P" + Value);

        public static bool operator ==(PeerId a, PeerId b) => a.Value == b.Value;
        public static bool operator !=(PeerId a, PeerId b) => a.Value != b.Value;
    }
}
