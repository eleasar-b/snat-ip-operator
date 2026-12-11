using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace SnatIpOperator.Firewall;

/// <summary>
/// HTTP helpers shared by the firewall providers.
/// </summary>
internal static class FirewallHttp
{
    /// <summary>Reads an API key from a file (secret mount).</summary>
    public static string ReadApiKey(string? apiKeyFile)
    {
        if (string.IsNullOrWhiteSpace(apiKeyFile) || !File.Exists(apiKeyFile))
        {
            throw new InvalidOperationException($"API key file '{apiKeyFile}' is missing.");
        }

        return File.ReadAllText(apiKeyFile).Trim();
    }

    /// <summary>
    /// Handler that validates the server certificate against the system trust store,
    /// an optional custom CA (PEM), or not at all if <paramref name="insecureSkipTlsVerify"/> is set.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(string? caCertificatePath, bool insecureSkipTlsVerify)
    {
        var handler = new SocketsHttpHandler();
        if (insecureSkipTlsVerify)
        {
            // Opt-in only, for first tests against a self-signed certificate.
#pragma warning disable CA5359
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
#pragma warning restore CA5359
            return handler;
        }

        if (string.IsNullOrWhiteSpace(caCertificatePath))
        {
            return handler;
        }

        var ca = X509CertificateLoader.LoadCertificateFromFile(caCertificatePath);
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            if (certificate is null)
            {
                return false;
            }

            if (errors == SslPolicyErrors.None)
            {
                return true;
            }

            // Only tolerate chain errors; name mismatches stay errors.
            if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
            {
                return false;
            }

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            return chain.Build(leaf);
        };

        return handler;
    }
}
