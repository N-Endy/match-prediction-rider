namespace MatchPredictor.Domain.Models;

public enum ComparisonMarketGroup
{
    Result = 0,
    Goals25 = 1,
    Btts = 2
}

public enum ComparisonAgreement
{
    Agree = 0,
    Flip = 1,
    MarginalFlip = 2,
    Weaker = 3,
    Stronger = 4,
    NoSource = 5,
    NoApp = 6
}
