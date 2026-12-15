// Copyright 2026 Entex Interactive

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Vertex.Server
{
    /// <summary>
    /// The server's TLS certificates (<c>VX_TLS_CERT</c>/<c>VX_TLS_KEY</c>), and which one each connection gets.
    /// </summary>
    /// <remarks>
    /// A client that connects by name sends it in the TLS handshake (SNI): it gets the first certificate whose names
    /// cover it, so a Cloudflare tunnel asking for <c>vertex.example.com</c> gets the Cloudflare Origin certificate it
    /// verifies. A client that connects by IP address sends no name: it gets the first certificate made out to an IP
    /// address, e.g. a private-CA certificate for <c>https://192.168.10.10:8443</c>. Anything else gets the first
    /// certificate, which is all there is with a single one.
    /// </remarks>
    public sealed class TlsCertificateSelector
    {
        private readonly List<Entry> _entries;

        private TlsCertificateSelector(List<Entry> entries)
        {
            _entries = entries;
        }

        private sealed record Entry(X509Certificate2 Certificate, string[] DnsNames, IPAddress[] Addresses);

        /// <summary>
        /// Every certificate, with the names and addresses it covers, for the startup log.
        /// </summary>
        public IEnumerable<(X509Certificate2 Certificate, IReadOnlyList<string> Names)> Certificates =>
            _entries.Select(e => (e.Certificate, (IReadOnlyList<string>)e.DnsNames.Concat(e.Addresses.Select(a => a.ToString())).ToList()));

        /// <summary>
        /// Loads every certificate and key pair.
        /// </summary>
        /// <exception cref="InvalidOperationException">A file isn't a PEM certificate with its matching key.</exception>
        public static TlsCertificateSelector Load(IReadOnlyList<TlsCertificateFiles> files)
        {
            List<Entry> entries = new();
            foreach (TlsCertificateFiles pair in files)
            {
                X509Certificate2 certificate;
                try
                {
                    certificate = LoadCertificate(pair.CertificatePath, pair.KeyPath);
                }
                catch (CryptographicException ex)
                {
                    throw new InvalidOperationException($"Can't load the TLS certificate '{pair.CertificatePath}' with the key '{pair.KeyPath}': {ex.Message} " +
                                                        $"Check that both are PEM files and that the key belongs to the certificate ({ServerSettings.TlsCertificateVariable}/{ServerSettings.TlsKeyVariable} pair them in order).", ex);
                }

                X509SubjectAlternativeNameExtension? names = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
                string[] dnsNames = names?.EnumerateDnsNames().ToArray() ?? [];
                IPAddress[] addresses = names?.EnumerateIPAddresses().ToArray() ?? [];
                entries.Add(new Entry(certificate, dnsNames, addresses));
            }

            return new TlsCertificateSelector(entries);
        }

        /// <summary>
        /// The certificate for a connection that asked for <paramref name="hostName"/> (null or empty when the client
        /// connected by IP address).
        /// </summary>
        public X509Certificate2 Select(string? hostName)
        {
            if (string.IsNullOrEmpty(hostName))
            {
                foreach (Entry entry in _entries)
                {
                    if (entry.Addresses.Length > 0) return entry.Certificate;
                }

                return _entries[0].Certificate;
            }

            IPAddress? address = IPAddress.TryParse(hostName, out IPAddress? parsed) ? parsed : null;
            foreach (Entry entry in _entries)
            {
                if (address is not null ? entry.Addresses.Contains(address) : entry.DnsNames.Any(name => Matches(name, hostName))) return entry.Certificate;
            }

            return _entries[0].Certificate;
        }

        /// <summary>
        /// A certificate name covers a host name exactly, or as a wildcard for one label (<c>*.example.com</c> covers
        /// <c>a.example.com</c> but not <c>example.com</c> or <c>a.b.example.com</c>).
        /// </summary>
        private static bool Matches(string pattern, string hostName)
        {
            if (!pattern.StartsWith("*.", StringComparison.Ordinal)) return string.Equals(pattern, hostName, StringComparison.OrdinalIgnoreCase);

            int dot = hostName.IndexOf('.');
            return dot > 0 && string.Equals(pattern[1..], hostName[dot..], StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Loads a PEM certificate and key, e.g. a Cloudflare Origin CA certificate.
        /// </summary>
        private static X509Certificate2 LoadCertificate(string certificatePath, string keyPath)
        {
            // A key loaded from PEM is ephemeral, which Windows' TLS stack can't use; round-tripping through PKCS#12
            // gives it a persisted key. Harmless on Linux.
            using X509Certificate2 pem = X509Certificate2.CreateFromPemFile(certificatePath, keyPath);
            return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        }
    }
}
