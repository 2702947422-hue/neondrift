using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Rooms;

/// <summary>名次：完赛的按用时，未完赛的按进度，再相同按名字；等下一局的人排最后。</summary>
internal sealed class RaceOrder : IComparer<RoomPlayerRow>
{
    public static readonly RaceOrder Instance = new();

    public int Compare(RoomPlayerRow? a, RoomPlayerRow? b)
    {
        if (a!.Waiting != b!.Waiting) return a.Waiting ? 1 : -1;
        if (a.Fin != b.Fin) return a.Fin ? -1 : 1;
        if (a.Fin) return a.TMs.CompareTo(b.TMs);
        var byProgress = b.Prog.CompareTo(a.Prog);
        return byProgress != 0 ? byProgress : DisplayName.Compare(a.Name, b.Name);
    }
}
