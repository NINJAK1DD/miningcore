use noise_sv2::Responder;
use std::path::PathBuf;
use std::time::{Duration, Instant};
use sv2_server_identity::{decode_public_key, unix_time, Result, ServerIdentity};

// Only the protected static key and public certificate paths can change content.
// The authority pin comes from startup and stays fixed for the process generation.
pub struct OnlineIdentity {
    key: PathBuf,
    certificate: PathBuf,
    authority: String,
    next_check: Instant,
    active: Option<ServerIdentity>,
}

impl OnlineIdentity {
    pub fn load(key: &str, certificate: &str, authority: &str) -> Result<Self> {
        let mut credentials = Self {
            key: key.into(),
            certificate: certificate.into(),
            authority: authority.to_owned(),
            next_check: Instant::now(),
            active: None,
        };
        credentials.refresh()?;
        Ok(credentials)
    }

    pub fn refresh(&mut self) -> Result<()> {
        self.next_check = Instant::now() + Duration::from_secs(30);
        self.active = None;
        let replacement = ServerIdentity::load(
            &self.key,
            &self.certificate,
            decode_public_key(&self.authority)?,
            unix_time()?,
        )?;
        self.active = Some(replacement);
        Ok(())
    }

    pub fn check(&mut self) {
        if Instant::now() >= self.next_check {
            let _ = self.refresh();
        }
    }

    pub fn responder(&mut self) -> Result<Box<Responder>> {
        self.check();
        self.active
            .as_ref()
            .ok_or("server credentials unavailable")?
            .responder(unix_time()?)
    }

    pub fn expiry(&self) -> u32 {
        self.active.as_ref().map_or(0, ServerIdentity::expires_at)
    }

    pub fn status(&mut self, force: bool) -> [u8; 5] {
        if force {
            let _ = self.refresh();
        } else {
            self.check();
        }
        let mut status = [0; 5];
        status[1..].copy_from_slice(&self.expiry().to_le_bytes());
        if let (Some(active), Ok(now)) = (&self.active, unix_time()) {
            status[0] = u8::from(active.check_time(now).is_ok());
        }
        status
    }
}
