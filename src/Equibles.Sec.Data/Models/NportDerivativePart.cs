namespace Equibles.Sec.Data.Models;

/// <summary>What one <see cref="NportDerivative"/> row states about its holding.</summary>
public enum NportDerivativePart
{
    /// <summary>The contract the fund holds; every derivative holding has exactly one, first.</summary>
    Contract,

    /// <summary>The derivative the contract is written on, e.g. the swap under a swaption.</summary>
    Underlying,

    /// <summary>One component of the index or custom basket the contract refers to.</summary>
    Component,

    /// <summary>A further counterparty of a contract that names more than one.</summary>
    Counterparty,

    /// <summary>A further notional amount of a contract that states more than one.</summary>
    Notional,

    /// <summary>A further other-identifier of a reference or component that states more than one.</summary>
    Identifier,
}
