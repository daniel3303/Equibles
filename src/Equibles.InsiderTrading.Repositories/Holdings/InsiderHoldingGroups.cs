namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>Joins balances into groups, where joining A with B and B with C puts all three in one.</summary>
internal sealed class InsiderHoldingGroups
{
    private readonly Dictionary<InsiderHoldingBalance, InsiderHoldingBalance> _parents = new(
        ReferenceEqualityComparer.Instance
    );

    public void Join(InsiderHoldingBalance left, InsiderHoldingBalance right)
    {
        var (a, b) = (Root(left), Root(right));
        if (!ReferenceEquals(a, b))
            _parents[a] = b;
    }

    public InsiderHoldingBalance Root(InsiderHoldingBalance balance)
    {
        while (_parents.TryGetValue(balance, out var parent))
            balance = parent;
        return balance;
    }
}
