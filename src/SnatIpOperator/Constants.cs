namespace SnatIpOperator;

public static class Constants
{
    public const string Group = "ipam.ebyte.ch";

    /// <summary>Annotation on the CiliumPodIPPool that references the SNATIPPool.</summary>
    public const string SnatPoolAnnotation = "ipam.ebyte.ch/snat-ip-pool";

    /// <summary>Finalizer the operator sets on CiliumPodIPPools.</summary>
    public const string Finalizer = "ipam.ebyte.ch/snat";

    /// <summary>Label on the allocation so allocations can be filtered per SNATIPPool.</summary>
    public const string PoolLabel = "ipam.ebyte.ch/snat-ip-pool";

    public static class Conditions
    {
        public const string Ready = "Ready";
        public const string PoolNotFound = "PoolNotFound";
        public const string PoolExhausted = "PoolExhausted";
        public const string FirewallError = "FirewallError";
    }
}
