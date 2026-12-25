#![cfg(target_os = "linux")]

use noise_sv2::Initiator;
use std::io::{Read, Write};
use std::process::{Child, Command, Stdio};
use sv2_server_identity::{encode_public_key, generate_key, issue_certificate, unix_time};

struct ChildSession(Child);

impl Drop for ChildSession {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

impl ChildSession {
    fn exchange(&mut self, command: u8, id: u64, seq: u64, data: &[u8]) -> (u8, Vec<u8>) {
        let mut header = vec![command];
        header.extend_from_slice(&id.to_le_bytes());
        header.extend_from_slice(&seq.to_le_bytes());
        header.extend_from_slice(&(data.len() as u32).to_le_bytes());
        let stdin = self.0.stdin.as_mut().unwrap();
        stdin.write_all(&header).unwrap();
        stdin.write_all(data).unwrap();
        let stdout = self.0.stdout.as_mut().unwrap();
        let mut reply = [0; 21];
        stdout.read_exact(&mut reply).unwrap();
        assert_eq!(header[1..17], reply[1..17]);
        let length = u32::from_le_bytes(reply[17..].try_into().unwrap());
        assert!(length < 1024);
        let mut body = vec![0; length as usize];
        stdout.read_exact(&mut body).unwrap();
        (reply[0], body)
    }
}

#[test]
fn actual_child_uses_only_preissued_certificate_and_scoped_session_state() {
    let signer = tempfile::tempdir().unwrap();
    let online = tempfile::tempdir().unwrap();
    let authority_key = signer.path().join("authority");
    let server_key = online.path().join("server");
    let cert = online.path().join("cert");
    let authority = generate_key(&authority_key).unwrap();
    let public = generate_key(&server_key).unwrap();
    let now = unix_time().unwrap();
    issue_certificate(&authority_key, public, now - 60, now + 600, &cert).unwrap();
    let next_key = online.path().join("next-key");
    let next_public = generate_key(&next_key).unwrap();
    let next_cert = online.path().join("next-cert");
    issue_certificate(
        &authority_key,
        next_public,
        now - 60,
        now + 1200,
        &next_cert,
    )
    .unwrap();
    drop(signer);
    let mut child = ChildSession(
        Command::new(env!("CARGO_BIN_EXE_miningcore-sv2-transport"))
            .arg(&server_key)
            .arg(&cert)
            .arg(encode_public_key(authority))
            .env_clear()
            .current_dir(online.path())
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()
            .unwrap(),
    );
    let hello = b"MCSV2\0\x01\0unique-generation";
    let hello = &hello[..24];
    child.0.stdin.as_mut().unwrap().write_all(hello).unwrap();
    let mut ready = [0u8; 28];
    child
        .0
        .stdout
        .as_mut()
        .unwrap()
        .read_exact(&mut ready)
        .unwrap();
    assert_eq!(&ready[..24], hello);
    assert_eq!(
        u32::from_le_bytes(ready[24..].try_into().unwrap()),
        now + 600
    );

    let mut client = Initiator::new(authority);
    let (tag, reply) = child.exchange(1, 41, 1, &client.step_0().unwrap());
    assert_eq!(tag, 0x81);
    let mut session = client.step_2(reply.try_into().unwrap()).unwrap();
    let payload = [0, 2, 0, 2, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    let mut header = vec![0, 0, 0, payload.len() as u8, 0, 0];
    session.encrypt(&mut header).unwrap();
    assert_eq!(child.exchange(2, 42, 2, &header), (0xff, vec![]));
    assert_eq!(
        child.exchange(2, 41, 3, &header),
        (0x82, 32u32.to_le_bytes().to_vec())
    );
    let mut encrypted = payload.to_vec();
    session.encrypt(&mut encrypted).unwrap();
    let (tag, input) = child.exchange(3, 41, 4, &encrypted);
    assert_eq!(tag, 0x83);
    assert_eq!(input[..6], [0, 0, 0, 16, 0, 0]);
    assert_eq!(input[6..], payload);
    let success = [0, 0, 1, 6, 0, 0, 2, 0, 0, 0, 0, 0];
    let (tag, wire) = child.exchange(4, 41, 5, &success);
    assert_eq!(tag, 0x84);
    assert_eq!(wire.len(), 44);
    let mut header = wire[..22].to_vec();
    let mut body = wire[22..].to_vec();
    session.decrypt(&mut header).unwrap();
    session.decrypt(&mut body).unwrap();
    assert_eq!(header, success[..6]);
    assert_eq!(body, success[6..]);
    assert_eq!(child.exchange(5, 41, 6, &[]), (0x85, vec![]));
    assert_eq!(child.exchange(4, 41, 7, &success), (0xff, vec![]));
    assert_eq!(child.exchange(1, 41, 8, &[0; 64]), (0xff, vec![]));
    // Keep an established connection through a partial file replacement and recovery.
    let mut existing = Initiator::new(authority);
    let (tag, reply) = child.exchange(1, 42, 9, &existing.step_0().unwrap());
    assert_eq!(tag, 0x81);
    let mut established = existing.step_2(reply.try_into().unwrap()).unwrap();
    std::fs::rename(next_key, &server_key).unwrap();
    assert_eq!(child.exchange(7, 0, 10, &[]), (0x86, vec![0; 5]));
    let mut rejected = Initiator::new(authority);
    assert_eq!(
        child.exchange(1, 43, 11, &rejected.step_0().unwrap()),
        (0xff, vec![])
    );
    std::fs::rename(next_cert, &cert).unwrap();
    let (tag, status) = child.exchange(7, 0, 12, &[]);
    assert_eq!(tag, 0x86);
    assert_eq!(status[0], 1);
    assert_eq!(
        u32::from_le_bytes(status[1..].try_into().unwrap()),
        now + 1200
    );
    assert_eq!(child.exchange(6, 0, 13, &[]), (tag, status));
    let mut next = Initiator::new(authority);
    let (tag, reply) = child.exchange(1, 44, 14, &next.step_0().unwrap());
    assert_eq!(tag, 0x81);
    next.step_2(reply.try_into().unwrap()).unwrap();
    let mut header = vec![0, 0, 0, 16, 0, 0];
    established.encrypt(&mut header).unwrap();
    assert_eq!(
        child.exchange(2, 42, 15, &header),
        (0x82, 32u32.to_le_bytes().to_vec())
    );
    drop(child.0.stdin.take());
    assert!(child.0.wait().unwrap().success());
}
