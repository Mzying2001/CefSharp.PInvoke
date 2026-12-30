"""One WebTransport endpoint for the Windows live event probe."""
import asyncio
import datetime as dt
import ipaddress
import json
import sys

from aioquic.asyncio import QuicConnectionProtocol, serve
from aioquic.h3.connection import H3_ALPN, H3Connection
from aioquic.h3.events import HeadersReceived
from aioquic.quic.configuration import QuicConfiguration
from aioquic.quic.events import ProtocolNegotiated
from cryptography import x509
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import ec


class Endpoint(QuicConnectionProtocol):
    http = None

    def quic_event_received(self, event):
        if isinstance(event, ProtocolNegotiated):
            self.http = H3Connection(self._quic, enable_webtransport=True)
        if self.http is None:
            return
        for message in self.http.handle_event(event):
            if isinstance(message, HeadersReceived):
                headers = dict(message.headers)
                accept = (headers.get(b":method") == b"CONNECT" and
                          headers.get(b":protocol") == b"webtransport" and
                          headers.get(b":path") == b"/transport")
                self.http.send_headers(message.stream_id, [
                    (b":status", b"200" if accept else b"404"),
                    (b"sec-webtransport-http3-draft", b"draft02"),
                ], end_stream=not accept)
                self.transmit()


async def main():
    host = "127.0.0.1"
    key = ec.generate_private_key(ec.SECP256R1())
    now = dt.datetime.now(dt.timezone.utc)
    name = x509.Name([x509.NameAttribute(x509.NameOID.COMMON_NAME, host)])
    cert = (x509.CertificateBuilder().subject_name(name).issuer_name(name)
            .public_key(key.public_key()).serial_number(x509.random_serial_number())
            .not_valid_before(now - dt.timedelta(minutes=1)).not_valid_after(now + dt.timedelta(hours=1))
            .add_extension(x509.SubjectAlternativeName([x509.IPAddress(ipaddress.ip_address(host))]), False)
            .sign(key, hashes.SHA256()))
    config = QuicConfiguration(is_client=False, alpn_protocols=H3_ALPN, max_datagram_frame_size=65536,
                               certificate=cert, private_key=key)
    server = await serve(host, 0, configuration=config, create_protocol=Endpoint)
    try:
        port = server._transport.get_extra_info("sockname")[1]
        print(json.dumps({"port": port, "hash": list(cert.fingerprint(hashes.SHA256()))}), flush=True)
        await asyncio.to_thread(sys.stdin.readline)
    finally:
        server.close()


if __name__ == "__main__":
    asyncio.run(main())
