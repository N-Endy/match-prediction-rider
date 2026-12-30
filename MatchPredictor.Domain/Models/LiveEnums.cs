namespace MatchPredictor.Domain.Models;

public enum LivePhase
{
    Scheduled = 0,
    FirstHalf = 1,
    HalfTime = 2,
    SecondHalf = 3,
    ExtraTime = 4,
    Finished = 5,
    Void = 6,
    Unknown = 7
}

public enum LiveMarket
{
    OverLine = 0,
    UnderLine = 1,
    BttsYes = 2,
    BttsNo = 3,
    HomeWin = 4,
    Draw = 5,
    AwayWin = 6,
    Dc1X = 7,
    DcX2 = 8,
    Dc12 = 9
}

public enum LivePickStatusKind
{
    Pending = 0,
    Winning = 1,
    Losing = 2,
    LockedWon = 3,
    LockedLost = 4,
    SettledWon = 5,
    SettledLost = 6,
    Void = 7
}
