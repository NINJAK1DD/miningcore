#![forbid(unsafe_code)]

//! Binary stdin/stdout only. The pool owns the listener, peer timeouts and admission.
use miningcore_sv2::transport::{Header, ReadResult, Session, ENCRYPTED_HEADER_SIZE};
use std::collections::HashMap;
use std::io::{self, Read, Write};
mod online_identity;
use online_identity::OnlineIdentity;
use std::process::ExitCode;
use sv2_server_identity::{protect_process, Result};

const MAGIC: &[u8; 8] = b"MCSV2\0\x01\0";
const MAX_SESSIONS: usize = 256;
const MAX_PENDING: usize = 16 * 1024 * 1024;
const MAX_FRAME: usize = 256 * 1024;
const OPEN: u8 = 1;
const HEADER: u8 = 2;
const CHUNK: u8 = 3;
const ENCRYPT: u8 = 4;
const CLOSE: u8 = 5;
const STATUS: u8 = 6;
const REFRESH: u8 = 7;
const CREDENTIALS: u8 = 0x86;
const HANDSHAKE: u8 = 0x81;
const NEED: u8 = 0x82;
const FRAME: u8 = 0x83;
const WIRE: u8 = 0x84;
const CLOSED: u8 = 0x85;
const REJECT: u8 = 0xff;

struct Peer {
    transport: Session,
    setup: bool,
}

struct Driver {
    identity: OnlineIdentity,
    peers: HashMap<u64, Peer>,
    last_open: u64,
}

fn encode_frame(header: Header, payload: &[u8]) -> Result<Vec<u8>> {
    let mut result = header.to_bytes()?.to_vec();
    result.extend_from_slice(payload);
    Ok(result)
}

impl Driver {
    fn dispatch(&mut self, tag: u8, id: u64, body: Vec<u8>) -> Result<(u8, Vec<u8>)> {
        if id == 0 && matches!(tag, STATUS | REFRESH) {
            return Ok((CREDENTIALS, self.identity.status(tag == REFRESH).to_vec()));
        }
        if id == 0 || matches!(tag, STATUS | REFRESH) {
            return Err("invalid connection ID");
        }
        if tag == OPEN {
            if id <= self.last_open || self.peers.len() >= MAX_SESSIONS {
                return Err("connection admission denied");
            }
            self.last_open = id;
            let act = body.try_into().map_err(|_| "invalid opening act")?;
            let responder = self.identity.responder()?;
            let (response, cipher) = responder.step_1(act).map_err(|_| "handshake failed")?;
            self.peers.insert(
                id,
                Peer {
                    transport: Session::new(cipher),
                    setup: false,
                },
            );
            return Ok((HANDSHAKE, response.to_vec()));
        }
        if tag == CLOSE {
            self.peers.remove(&id);
            return Ok((CLOSED, Vec::new()));
        }

        // Charge advertised plaintext sizes across all active sessions before allocating.
        let budget = if tag == HEADER {
            MAX_PENDING
                - self
                    .peers
                    .values()
                    .map(|p| p.transport.reserved_bytes())
                    .sum::<usize>()
        } else {
            0
        };
        let peer = self.peers.get_mut(&id).ok_or("unknown session")?;
        let read = match tag {
            HEADER => {
                let setup = peer.setup;
                peer.transport.header(&body, budget, |header| {
                    if !setup {
                        if header.extension != 0 || header.message != 0 {
                            return Err("expected setup");
                        }
                        return Ok(1291);
                    }
                    // No TLV extensions have been enabled by this transport revision.
                    // The managed handler owns negotiated mining capabilities and parsing.
                    Ok(match (header.extension, header.message) {
                        (0, 0x10) => 296,
                        (0, 0x13) => 298,
                        (0x8000, 0x16) => 40,
                        (0x8000, 0x18) => 260,
                        (0x8000, 0x1a) => 24,
                        (0x8000, 0x1b) => 24 + 1 + 32,
                        _ => MAX_FRAME,
                    })
                })?
            }
            CHUNK => peer.transport.chunk(body)?,
            ENCRYPT => {
                let (raw, payload) = body.split_at_checked(6).ok_or("missing frame header")?;
                let header =
                    Header::from_bytes(raw.try_into().map_err(|_| "invalid frame header")?);
                if !peer.setup && (header.extension != 0 || !matches!(header.message, 1 | 2)) {
                    return Err("expected setup response");
                }
                let wire = peer.transport.encrypt(header, payload, MAX_FRAME)?;
                if header.extension == 0 && header.message == 1 && payload.len() == 6 {
                    peer.setup = true;
                }
                return Ok((WIRE, wire));
            }
            _ => return Err("unknown request"),
        };
        match read {
            ReadResult::ChunkNeeded(n) => Ok((NEED, (n as u32).to_le_bytes().to_vec())),
            ReadResult::Complete(h, payload) => Ok((FRAME, encode_frame(h, &payload)?)),
        }
    }

    fn serve(&mut self, input: &mut impl Read, out: &mut impl Write) -> Result<()> {
        // Fresh pipe pair per process generation. Echo the host nonce during version negotiation.
        let mut hello = [0; 24];
        input
            .read_exact(&mut hello)
            .map_err(|_| "missing IPC hello")?;
        if &hello[..8] != MAGIC {
            return Err("unsupported IPC version");
        }
        out.write_all(&hello)
            .and_then(|_| out.write_all(&self.identity.expiry().to_le_bytes()))
            .and_then(|_| out.flush())
            .map_err(|_| "IPC hello failed")?;
        let mut expected = 1u64;
        loop {
            let mut record = [0u8; 21];
            match input.read(&mut record[..1]) {
                Ok(0) => return Ok(()),
                Ok(_) => (),
                Err(e) if e.kind() == io::ErrorKind::Interrupted => continue,
                Err(_) => return Err("IPC read failed"),
            }
            input
                .read_exact(&mut record[1..])
                .map_err(|_| "truncated IPC request")?;
            let tag = record[0];
            let id = u64::from_le_bytes(record[1..9].try_into().unwrap());
            let request = u64::from_le_bytes(record[9..17].try_into().unwrap());
            let length = u32::from_le_bytes(record[17..].try_into().unwrap()) as usize;
            if request != expected {
                return Err("invalid IPC request sequence");
            }
            expected = expected.checked_add(1).ok_or("IPC sequence exhausted")?;
            let valid_length = match tag {
                OPEN => length == 64,
                HEADER => length == ENCRYPTED_HEADER_SIZE,
                CHUNK => (17..=65535).contains(&length),
                ENCRYPT => (6..=MAX_FRAME + 6).contains(&length),
                CLOSE | STATUS | REFRESH => length == 0,
                _ => false,
            };
            if !valid_length {
                return Err("invalid IPC record");
            }
            let mut body = vec![0; length];
            input
                .read_exact(&mut body)
                .map_err(|_| "truncated IPC data")?;
            let (status, data) = self.dispatch(tag, id, body).unwrap_or_else(|_| {
                self.peers.remove(&id);
                (REJECT, Vec::new())
            });
            record[0] = status;
            record[17..].copy_from_slice(&(data.len() as u32).to_le_bytes());
            out.write_all(&record)
                .and_then(|_| out.write_all(&data))
                .and_then(|_| out.flush())
                .map_err(|_| "IPC output failed")?;
        }
    }
}

fn run() -> Result<()> {
    protect_process()?;
    let args: Vec<_> = std::env::args().skip(1).collect();
    let [key, cert, authority] = args.as_slice() else {
        return Err("usage: miningcore-sv2-transport SERVER_KEY CERT AUTHORITY_BASE58CHECK");
    };
    let identity = OnlineIdentity::load(key, cert, authority)?;
    Driver {
        identity,
        peers: HashMap::new(),
        last_open: 0,
    }
    .serve(&mut io::stdin().lock(), &mut io::stdout().lock())
}

fn main() -> ExitCode {
    match run() {
        Ok(()) => ExitCode::SUCCESS,
        Err(message) => {
            eprintln!("{message}");
            ExitCode::FAILURE
        }
    }
}
