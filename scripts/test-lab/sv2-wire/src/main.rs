//! Lab-only initiator. The peer must return the exact pinned Common response.
use noise_sv2::{Error as NoiseError, Initiator, INITIATOR_EXPECTED_HANDSHAKE_MESSAGE_SIZE};
use std::error::Error;
use std::io::{self, Read, Write};
use std::net::{Ipv4Addr, SocketAddrV4, TcpStream};
use std::thread;
use std::time::{Duration, Instant};
mod standard;

type Result<T> = std::result::Result<T, Box<dyn Error>>;

// Common setup for a standard-jobs-only device. The payload is protocol 0, v2..2,
// flags 1, "127.0.0.1", LE port, vendor "Miningcore", hardware "wire", firmware "1", and an empty device ID.
const SETUP_HEADER: [u8; 6] = [0, 0, 0, 40, 0, 0];
const SUCCESS_HEADER: [u8; 6] = [0, 0, 1, 6, 0, 0];
const SUCCESS_BODY: [u8; 6] = [2, 0, 0, 0, 0, 0];

fn connect(port: u16) -> Result<TcpStream> {
    let addr = SocketAddrV4::new(Ipv4Addr::LOCALHOST, port);
    let deadline = Instant::now() + Duration::from_secs(10);
    loop {
        match TcpStream::connect_timeout(&addr.into(), Duration::from_secs(1)) {
            Ok(stream) => {
                let timeout = Some(Duration::from_secs(4));
                stream.set_read_timeout(timeout)?;
                stream.set_write_timeout(timeout)?;
                stream.set_nodelay(true)?;
                return Ok(stream);
            }
            Err(err)
                if err.kind() == io::ErrorKind::ConnectionRefused && Instant::now() < deadline =>
            {
                thread::sleep(Duration::from_millis(50));
            }
            Err(err) => return Err(err.into()),
        }
    }
}

fn probe(
    port: u16,
    authority: [u8; 32],
    expect_trust: bool,
    listener_only: bool,
    identities: Option<(&str, &str)>,
) -> Result<()> {
    let mut stream = connect(port)?;
    let mut client = Initiator::from_raw_k(authority).map_err(|_| "invalid lab public key")?;
    stream.write_all(&client.step_0().map_err(|_| "initiator handshake failed")?)?;
    let mut reply = [0; INITIATOR_EXPECTED_HANDSHAKE_MESSAGE_SIZE];
    stream.read_exact(&mut reply)?;
    let mut session = match client.step_2(reply) {
        Ok(session) if expect_trust => session,
        Err(NoiseError::InvalidCertificate(_)) if !expect_trust => return Ok(()),
        _ => return Err("unexpected authority verification result".into()),
    };

    let mut body = vec![0, 2, 0, 2, 0, 1, 0, 0, 0, 9];
    body.extend_from_slice(b"127.0.0.1");
    body.extend_from_slice(&port.to_le_bytes());
    body.extend_from_slice(b"\x0aMiningcore\x04wire\x011\x00");
    for mut plaintext in [SETUP_HEADER.to_vec(), body] {
        session
            .encrypt(&mut plaintext)
            .map_err(|_| "encrypt failed")?;
        stream.write_all(&plaintext)?;
    }
    // Read exactly one fixed-size authenticated header and one bounded fixture payload.
    // The test never allocates from a network-supplied length.
    let response: [&[u8]; 2] = if listener_only {
        [&[0, 0, 2, 25, 0, 0], b"\0\0\0\0\x14unsupported-protocol"]
    } else if identities.is_some() {
        [&SUCCESS_HEADER, &[2, 0, 1, 0, 0, 0]]
    } else {
        [&SUCCESS_HEADER, &SUCCESS_BODY]
    };
    for expected in response {
        let mut ciphertext = vec![0; expected.len() + noise_sv2::AEAD_MAC_LEN];
        stream.read_exact(&mut ciphertext)?;
        session
            .decrypt(&mut ciphertext)
            .map_err(|_| "decrypt failed")?;
        if ciphertext != expected {
            return Err("unexpected authenticated setup response".into());
        }
    }
    if let Some((first, second)) = identities {
        standard::check(stream, session, first, second)?;
    }
    Ok(())
}

fn main() -> Result<()> {
    let args: Vec<_> = std::env::args().skip(1).collect();
    let (port, trusted, other, listener_only, identities) = match args.as_slice() {
        [port, trusted, other] => (port, trusted, other, false, None),
        [port, trusted, other, mode] if mode == "--listener-only" => (port, trusted, other, true, None),
        [port, trusted, other, mode, a, b] if mode == "--standard" => (port, trusted, other, false, Some((a.as_str(), b.as_str()))),
        _ => return Err("expected port, two public keys and optional --listener-only or --standard ADDRESS ADDRESS".into()),
    };
    let port = port.parse()?;
    let key = |value: &str| -> Result<[u8; 32]> {
        let mut key = [0; 32];
        hex::decode_to_slice(value, &mut key)?;
        Ok(key)
    };
    probe(port, key(other)?, false, listener_only, identities)?;
    probe(port, key(trusted)?, true, listener_only, identities)?;
    println!("Pool authority rejection and authenticated Common setup fixtures passed");
    Ok(())
}
