using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeSslInfo : ISslInfo
    {
        public CertStatus CertStatus { get; }
        public X509Certificate2 X509Certificate { get; }

        internal RuntimeSslInfo(nint info)
        {
            var native = (cef_sslinfo_t*)info;
            CertStatus = (CertStatus)native->get_cert_status_fn(info);
            using var certificate = CefReference.Take(native->get_x509_certificate_fn(info));
            X509Certificate = certificate.Use(ReadCertificate);
        }

        internal static X509Certificate2 ReadCertificate(nint cert)
        {
            using var data = CefReference.Take(((cef_x509_certificate_t*)cert)->get_derencoded_fn(cert));
            return data.Use(pointer =>
            {
                var value = (cef_binary_value_t*)pointer;
                nuint size = value->get_size_fn(pointer);
                var bytes = new byte[checked((int)size)];
                fixed (byte* buffer = bytes)
                {
                    if (value->get_data_fn(pointer, (nint)buffer, size, 0) != size)
                        throw new InvalidOperationException("Incomplete certificate data.");
                }
                return new X509Certificate2(bytes);
            });
        }
    }

    internal sealed unsafe class ClientCertificateChoice : ISelectClientCertificateCallback
    {
        private readonly CefReference[] candidates;
        private readonly X509Certificate2[] certificates;
        private CefReference? callback;
        public bool IsDisposed => Volatile.Read(ref callback) == null;

        internal ClientCertificateChoice(nint pointer, nuint count, nint list)
        {
            candidates = new CefReference[checked((int)count)];
            certificates = new X509Certificate2[candidates.Length];
            callback = CefReference.Retain(pointer);
            try
            {
                for (int i = 0; i < candidates.Length; i++)
                {
                    candidates[i] = CefReference.Retain(((nint*)list)[i]);
                    certificates[i] = candidates[i].Use(RuntimeSslInfo.ReadCertificate);
                }
            }
            catch { Dispose(); throw; }
        }

        internal X509Certificate2Collection Choices => new(certificates);

        public void Select(X509Certificate2? certificate)
        {
            int index = certificate == null ? -1 : Array.IndexOf(certificates, certificate);
            if (certificate != null && index < 0) { throw new ArgumentException("Unknown certificate.", nameof(certificate)); }
            Finish(true, index);
        }

        public void Dispose() => Finish(false, -1);

        private void Finish(bool select, int index)
        {
            using var owner = Interlocked.Exchange(ref callback, null);
            if (owner == null)
            {
                ObjectDisposedException.ThrowIf(select, this);
                return;
            }
            try
            {
                if (!select) { return; }
                owner.Use(p =>
                {
                    nint selected = index < 0 ? 0 : candidates[index].Use(c => { CefReference.AddRef(c); return c; });
                    ((cef_select_client_certificate_callback_t*)p)->select_fn(p, selected);
                    return 0;
                });
            }
            finally
            {
                foreach (var candidate in candidates) { candidate?.Dispose(); }
            }
        }
    }
}
