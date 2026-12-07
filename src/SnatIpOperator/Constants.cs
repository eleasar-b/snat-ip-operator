namespace SnatIpOperator;

public static class Constants
{
    public const string Group = "ipam.ebyte.ch";

    /// <summary>Annotation auf dem CiliumPodIPPool, die auf den SNATIPPool zeigt.</summary>
    public const string SnatPoolAnnotation = "ipam.ebyte.ch/snat-ip-pool";

    /// <summary>Finalizer, den der Operator auf CiliumPodIPPools setzt.</summary>
    public const string Finalizer = "ipam.ebyte.ch/snat";

    /// <summary>Label auf der Allocation, damit sie sich pro SNATIPPool filtern lässt.</summary>
    public const string PoolLabel = "ipam.ebyte.ch/snat-ip-pool";

    public static class Conditions
    {
        public const string Ready = "Ready";
        public const string PoolNotFound = "PoolNotFound";
        public const string PoolExhausted = "PoolExhausted";
        public const string FirewallError = "FirewallError";
    }
}
