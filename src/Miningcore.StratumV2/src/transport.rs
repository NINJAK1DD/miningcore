//! Session-owned AEAD state. An error in either direction retires the entire session.
use crate::Result;
use noise_sv2::{NoiseEngine, AEAD_MAC_LEN};

pub const HEADER_SIZE: usize = 6;
pub const ENCRYPTED_HEADER_SIZE: usize = HEADER_SIZE + AEAD_MAC_LEN;
pub const CHUNK_SIZE: usize = u16::MAX as usize - AEAD_MAC_LEN;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct Header {
    pub extension: u16,
    pub message: u8,
    pub length: usize,
}

impl Header {
    pub fn from_bytes(bytes: [u8; HEADER_SIZE]) -> Self {
        Self {
            extension: u16::from_le_bytes([bytes[0], bytes[1]]),
            message: bytes[2],
            length: u32::from_le_bytes([bytes[3], bytes[4], bytes[5], 0]) as usize,
        }
    }

    pub fn to_bytes(self) -> Result<[u8; HEADER_SIZE]> {
        if self.length > 0x00ff_ffff {
            return Err("frame length exceeds U24");
        }
        let ext = self.extension.to_le_bytes();
        let size = (self.length as u32).to_le_bytes();
        Ok([ext[0], ext[1], self.message, size[0], size[1], size[2]])
    }
}

pub struct Session {
    cipher: Option<NoiseEngine>,
    pending: Option<Header>,
    received: Vec<u8>,
}

pub enum ReadResult {
    ChunkNeeded(usize),
    Complete(Header, Vec<u8>),
}

impl Session {
    pub fn new(cipher: NoiseEngine) -> Self {
        Self {
            cipher: Some(cipher),
            pending: None,
            received: Vec::new(),
        }
    }

    fn with_cipher<T>(
        &mut self,
        action: impl FnOnce(&mut Self, &mut NoiseEngine) -> Result<T>,
    ) -> Result<T> {
        let mut cipher = self.cipher.take().ok_or("session is closed")?;
        match action(self, &mut cipher) {
            Ok(value) => {
                self.cipher = Some(cipher);
                Ok(value)
            }
            Err(err) => {
                self.pending = None;
                self.received = Vec::new();
                Err(err)
            }
        }
    }

    /// The caller sets both the negotiated message cap and remaining shared read budget.
    pub fn header(
        &mut self,
        ciphertext: &[u8],
        budget: usize,
        message_limit: impl FnOnce(Header) -> Result<usize>,
    ) -> Result<ReadResult> {
        self.with_cipher(|state, cipher| {
            if state.pending.is_some() || ciphertext.len() != ENCRYPTED_HEADER_SIZE {
                return Err("unexpected encrypted header");
            }
            let mut plain = ciphertext.to_vec();
            cipher
                .decrypt(&mut plain)
                .map_err(|_| "invalid authenticated header")?;
            let header =
                Header::from_bytes(plain.try_into().map_err(|_| "invalid plaintext header")?);
            if header.length > message_limit(header)?.min(budget) {
                return Err("frame exceeds admission budget");
            }
            if header.length == 0 {
                return Ok(ReadResult::Complete(header, Vec::new()));
            }
            state
                .received
                .try_reserve_exact(header.length)
                .map_err(|_| "frame allocation failed")?;
            state.pending = Some(header);
            Ok(ReadResult::ChunkNeeded(
                header.length.min(CHUNK_SIZE) + AEAD_MAC_LEN,
            ))
        })
    }

    pub fn chunk(&mut self, mut ciphertext: Vec<u8>) -> Result<ReadResult> {
        self.with_cipher(|state, cipher| {
            let header = state.pending.ok_or("unexpected encrypted payload")?;
            let left = header.length - state.received.len();
            if ciphertext.len() != left.min(CHUNK_SIZE) + AEAD_MAC_LEN {
                return Err("invalid encrypted chunk length");
            }
            cipher
                .decrypt(&mut ciphertext)
                .map_err(|_| "invalid authenticated payload")?;
            state.received.extend_from_slice(&ciphertext);
            let left = header.length - state.received.len();
            if left > 0 {
                return Ok(ReadResult::ChunkNeeded(left.min(CHUNK_SIZE) + AEAD_MAC_LEN));
            }
            state.pending = None;
            Ok(ReadResult::Complete(
                header,
                std::mem::take(&mut state.received),
            ))
        })
    }

    pub fn encrypt(&mut self, header: Header, payload: &[u8], limit: usize) -> Result<Vec<u8>> {
        self.with_cipher(|_, cipher| {
            if header.length != payload.len() || header.length > limit {
                return Err("invalid outgoing frame length");
            }
            let mut output = header.to_bytes()?.to_vec();
            cipher
                .encrypt(&mut output)
                .map_err(|_| "header encryption failed")?;
            let wire_len = payload.len() + AEAD_MAC_LEN * payload.len().div_ceil(CHUNK_SIZE);
            output
                .try_reserve_exact(wire_len)
                .map_err(|_| "frame allocation failed")?;
            for chunk in payload.chunks(CHUNK_SIZE) {
                let mut data = chunk.to_vec();
                cipher
                    .encrypt(&mut data)
                    .map_err(|_| "payload encryption failed")?;
                output.extend_from_slice(&data);
            }
            Ok(output)
        })
    }

    pub fn reserved_bytes(&self) -> usize {
        self.pending.map_or(0, |h| h.length)
    }
}
