using System.Security.Cryptography.X509Certificates;
using Noctis.Mobile.Services.Account;

namespace Noctis.Android.Services;

/// <summary>
/// The account service's HTTP handler on Android (<see cref="NoctisHandlerFactory"/>).
/// HttpClientHandler is AndroidMessageHandler here (the SDK's default native handler), whose
/// validation callback receives the server's leaf certificate and the platform's verdict. The
/// service's check alone decides. For the computer's own addresses that is the pin: the
/// policy errors count for nothing there, both ways — its certificate is self-signed (so
/// errors are expected), and "no errors" from a public CA is never enough. Only at the public
/// address the owner set (12-12) does the service accept the platform's "no errors".
/// </summary>
public static class AndroidNoctisHttp
{
    public static HttpMessageHandler CreateHandler(NoctisCertificateCheck acceptCertificate) =>
        new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
                cert != null && acceptCertificate(cert, errors == System.Net.Security.SslPolicyErrors.None),
            // The desktop never redirects; following one would send the device key header on.
            AllowAutoRedirect = false,
        };
}
