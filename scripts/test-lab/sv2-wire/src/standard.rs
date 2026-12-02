//! Negative-path and isolation fixtures. The separate unmodified SRI miner proves PoW interoperability.
use super::Result;
use noise_sv2::{NoiseEngine, AEAD_MAC_LEN};
use std::io::{Read, Write};
use std::net::TcpStream;

struct Peer(TcpStream, NoiseEngine);

impl Peer {
    fn send(&mut self, extension: u16, message: u8, payload: &[u8]) -> Result<()> {
        let mut header = extension.to_le_bytes().to_vec();
        header.push(message);
        header.extend_from_slice(&(payload.len() as u32).to_le_bytes()[..3]);
        for mut part in [header, payload.to_vec()] {
            self.1.encrypt(&mut part).map_err(|_| "encrypt")?;
            self.0.write_all(&part)?;
        }
        Ok(())
    }

    fn part(&mut self, length: usize) -> Result<Vec<u8>> {
        let mut data = vec![0; length + AEAD_MAC_LEN];
        self.0.read_exact(&mut data)?;
        self.1.decrypt(&mut data).map_err(|_| "decrypt")?;
        Ok(data)
    }

    fn receive(&mut self, extension: u16, message: u8) -> Result<Vec<u8>> {
        let header = self.part(6)?;
        assert_eq!(&header[..2], &extension.to_le_bytes());
        assert_eq!(header[2], message);
        let length = u32::from_le_bytes([header[3], header[4], header[5], 0]);
        assert!(length <= 512);
        self.part(length as usize)
    }

    fn open_request(&mut self, request: u32, identity: &str) -> Result<()> {
        let mut data = request.to_le_bytes().to_vec();
        data.push(identity.len().try_into()?);
        data.extend_from_slice(identity.as_bytes());
        data.extend_from_slice(&1f32.to_le_bytes());
        data.extend_from_slice(&[0xff; 32]);
        self.send(0, 0x10, &data)
    }

    fn open(&mut self, request: u32, identity: &str) -> Result<Job> {
        self.open_request(request, identity)?;
        let success = self.receive(0, 0x11)?;
        assert_eq!(word(&success, 0), request);
        let channel = word(&success, 4);
        let job = self.receive(0x8000, 0x15)?;
        let prev = self.receive(0x8000, 0x20)?;
        assert_eq!(job.len(), 45);
        assert_eq!(prev.len(), 48);
        assert_eq!(word(&job, 0), channel);
        assert_eq!(&job[..8], &prev[..8]);
        assert_eq!(job[8], 0);
        Ok(Job {
            channel,
            id: word(&job, 4),
            version: word(&job, 9),
            time: word(&prev, 40),
            root: job[13..].to_vec(),
        })
    }

    fn reject(&mut self, fields: [u32; 6], expected: &str) -> Result<()> {
        let payload: Vec<u8> = fields.into_iter().flat_map(u32::to_le_bytes).collect();
        self.send(0x8000, 0x1a, &payload)?;
        let error = self.receive(0x8000, 0x1d)?;
        assert_eq!(&error[..8], &payload[..8]);
        assert_eq!(error[8] as usize, expected.len());
        assert_eq!(&error[9..], expected.as_bytes());
        Ok(())
    }
}

fn word(data: &[u8], offset: usize) -> u32 {
    u32::from_le_bytes(data[offset..offset + 4].try_into().unwrap())
}

struct Job {
    channel: u32,
    id: u32,
    version: u32,
    time: u32,
    root: Vec<u8>,
}

pub(super) fn check(
    stream: TcpStream,
    session: NoiseEngine,
    first: &str,
    second: &str,
) -> Result<()> {
    assert_ne!(first, second);
    let mut peer = Peer(stream, session);
    peer.open_request(0, "invalid-address.worker")?;
    let error = peer.receive(0, 0x12)?;
    assert_eq!(&error[5..], b"unknown-user");
    let a = peer.open(1, &format!("{first}.first"))?;
    let b = peer.open(2, &format!("{second}.second"))?;
    assert_ne!(a.channel, b.channel);
    assert_ne!(a.id, b.id);
    assert_ne!(a.root, b.root);
    let mut update = a.channel.to_le_bytes().to_vec();
    update.extend_from_slice(&0f32.to_le_bytes());
    update.extend_from_slice(&[0; 32]);
    peer.send(0x8000, 0x16, &update)?;
    let error = peer.receive(0x8000, 0x17)?;
    assert_eq!(word(&error, 0), a.channel);
    assert_eq!(&error[5..], b"max-target-out-of-range");
    update[8..].fill(0xff);
    peer.send(0x8000, 0x16, &update)?;
    let target = peer.receive(0x8000, 0x21)?;
    assert_eq!(word(&target, 0), a.channel);
    let mut expected = [0xff; 32];
    expected[29..].copy_from_slice(&[0x0f, 0, 0]);
    assert_eq!(&target[4..], &expected);
    peer.reject([b.channel, 0, a.id, 0, a.time, a.version], "stale-share")?;
    peer.reject(
        [a.channel, 0, a.id, 0, a.time, a.version ^ 1],
        "version-rolling-not-allowed",
    )?;
    peer.reject(
        [a.channel, 0, a.id, 0, a.time, a.version],
        "invalid-sequence-number",
    )?;
    peer.reject(
        [a.channel, 1, a.id, 0, a.time - 1, a.version],
        "invalid-ntime",
    )?;
    let mut close = a.channel.to_le_bytes().to_vec();
    close.push(0);
    peer.send(0x8000, 0x18, &close)?;
    peer.reject(
        [a.channel, 2, a.id, 0, a.time, a.version],
        "invalid-channel-id",
    )?;
    Ok(())
}
