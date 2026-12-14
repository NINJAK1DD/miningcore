use miningcore_sv2::transport::{Header, ReadResult, Session, CHUNK_SIZE};
use noise_sv2::{Initiator, NoiseEngine, Responder, SignatureNoiseMessage};
use secp256k1::{rand, Keypair, Secp256k1};

fn pair() -> (NoiseEngine, Session) {
    let curve = Secp256k1::new();
    let authority = Keypair::new(&curve, &mut rand::thread_rng());
    let server = Keypair::new(&curve, &mut rand::thread_rng());
    let cert = SignatureNoiseMessage::sign(1, 100, &server.x_only_public_key().0, &authority);
    let mut client = Initiator::new(authority.x_only_public_key().0);
    let responder = Responder::from_certificate(server, cert);
    let (reply, cipher) = responder.step_1(client.step_0().unwrap()).unwrap();
    (
        client.step_2_with_now(reply, 50).unwrap(),
        Session::new(cipher),
    )
}

#[test]
fn payload_boundaries_and_separate_authenticated_header() {
    let (mut client, mut session) = pair();
    for length in [
        0,
        1,
        CHUNK_SIZE - 1,
        CHUNK_SIZE,
        CHUNK_SIZE + 1,
        2 * CHUNK_SIZE,
    ] {
        let header = Header {
            extension: 0x8002,
            message: 0x21,
            length,
        };
        let payload = vec![0x31; length];
        let wire = session.encrypt(header, &payload, length).unwrap();
        let size = (length as u32).to_le_bytes();
        let raw = [2, 128, 0x21, size[0], size[1], size[2]];
        let mut received = wire[..22].to_vec();
        client.decrypt(&mut received).unwrap();
        assert_eq!(received, raw);
        let mut decoded = Vec::new();
        for chunk in wire[22..].chunks(CHUNK_SIZE + 16) {
            let mut plain = chunk.to_vec();
            client.decrypt(&mut plain).unwrap();
            decoded.extend(plain);
        }
        assert_eq!(decoded, payload);

        let mut encrypted_header = raw.to_vec();
        client.encrypt(&mut encrypted_header).unwrap();
        let mut result = session
            .header(&encrypted_header, length, |h| {
                assert_eq!(h, header);
                Ok(length)
            })
            .unwrap();
        for part in payload.chunks(CHUNK_SIZE) {
            let mut chunk = part.to_vec();
            client.encrypt(&mut chunk).unwrap();
            assert!(matches!(result, ReadResult::ChunkNeeded(n) if n == chunk.len()));
            assert_eq!(session.reserved_bytes(), length);
            result = session.chunk(chunk).unwrap();
        }
        assert!(matches!(result, ReadResult::Complete(h, v) if h == header && v == payload));
        assert_eq!(session.reserved_bytes(), 0);
    }
}

#[test]
fn invalid_header_never_reaches_allocation_policy_and_closes_session() {
    let (mut client, mut session) = pair();
    let mut encrypted = vec![0, 0, 0, 1, 0, 0];
    client.encrypt(&mut encrypted).unwrap();
    let mut damaged = encrypted.clone();
    damaged[0] ^= 1;
    assert!(session
        .header(&damaged, 100, |_| panic!("unauthenticated length"))
        .is_err());
    assert_eq!(session.reserved_bytes(), 0);
    assert!(session.header(&encrypted, 100, |_| Ok(100)).is_err());
}

#[test]
fn resource_and_authentication_failures_release_reserved_capacity() {
    for (budget, limit) in [(1, 20), (20, 1), (20, 20)] {
        let (mut client, mut session) = pair();
        let mut header = vec![0, 0, 0, 10, 0, 0];
        client.encrypt(&mut header).unwrap();
        let result = session.header(&header, budget, |_| Ok(limit));
        if budget < 10 || limit < 10 {
            assert!(result.is_err());
        } else {
            assert!(matches!(result, Ok(ReadResult::ChunkNeeded(26))));
            assert!(session.chunk(vec![0; 26]).is_err());
        }
        assert_eq!(session.reserved_bytes(), 0);
        let outgoing = Header {
            extension: 0,
            message: 1,
            length: 0,
        };
        assert!(session.encrypt(outgoing, &[], 10).is_err());
    }
}
