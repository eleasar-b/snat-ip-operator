namespace SnatIpOperator.Firewall;

public sealed class SnatProviderException : Exception
{
    public SnatProviderException()
    {
    }

    public SnatProviderException(string message)
        : base(message)
    {
    }

    public SnatProviderException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
