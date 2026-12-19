pub const INDEX_HTML: &str = include_str!("../../../web/index.html");
pub const APP_CSS: &str = include_str!("../../../web/app.css");
pub const APP_JS: &str = include_str!("../../../web/app.js");

pub const APP_ICO: &[u8] = include_bytes!("../../../assets/icons/app.ico");

#[cfg(windows)]
pub mod icons {
    pub const TRAY_ONLINE_DARK: &[u8] = include_bytes!("../../../assets/icons/tray-online-dark.ico");
    pub const TRAY_ONLINE_LIGHT: &[u8] = include_bytes!("../../../assets/icons/tray-online-light.ico");
    pub const TRAY_RECONN_DARK: &[u8] = include_bytes!("../../../assets/icons/tray-reconnecting-dark.ico");
    pub const TRAY_RECONN_LIGHT: &[u8] = include_bytes!("../../../assets/icons/tray-reconnecting-light.ico");
    pub const TRAY_FAILED_DARK: &[u8] = include_bytes!("../../../assets/icons/tray-failed-dark.ico");
    pub const TRAY_FAILED_LIGHT: &[u8] = include_bytes!("../../../assets/icons/tray-failed-light.ico");
    pub const TRAY_IDLE_DARK: &[u8] = include_bytes!("../../../assets/icons/tray-idle-dark.ico");
    pub const TRAY_IDLE_LIGHT: &[u8] = include_bytes!("../../../assets/icons/tray-idle-light.ico");

    pub const BADGE_GREEN: &[u8] = include_bytes!("../../../assets/icons/green.png");
    pub const BADGE_BLUE: &[u8] = include_bytes!("../../../assets/icons/blue.png");
    pub const BADGE_YELLOW: &[u8] = include_bytes!("../../../assets/icons/yellow.png");
    pub const BADGE_RED: &[u8] = include_bytes!("../../../assets/icons/red.png");

    pub fn tray_ico_for(state: &str, light_taskbar: bool) -> &'static [u8] {
        match (state, light_taskbar) {
            ("online", true) => TRAY_ONLINE_LIGHT,
            ("online", false) => TRAY_ONLINE_DARK,
            ("reconnecting", true) => TRAY_RECONN_LIGHT,
            ("reconnecting", false) => TRAY_RECONN_DARK,
            ("failed", true) => TRAY_FAILED_LIGHT,
            ("failed", false) => TRAY_FAILED_DARK,
            (_, true) => TRAY_IDLE_LIGHT,
            (_, false) => TRAY_IDLE_DARK,
        }
    }

    /// Zero-dependency extractor for 32-bpp uncompressed BGRA DIB frames stored inside our `.ico` files.
    pub fn ico_to_rgba(ico: &[u8], preferred: u32) -> Option<(Vec<u8>, u32, u32)> {
        if ico.len() < 6 {
            return None;
        }
        let count = u16::from_le_bytes([ico[4], ico[5]]) as usize;
        if ico.len() < 6 + count * 16 {
            return None;
        }
        let mut best: Option<(u32, usize, usize, i64)> = None;
        for i in 0..count {
            let off = 6 + i * 16;
            let w = if ico[off] == 0 { 256u32 } else { ico[off] as u32 };
            let h = if ico[off + 1] == 0 { 256u32 } else { ico[off + 1] as u32 };
            if w != h {
                continue;
            }
            let size = u32::from_le_bytes([ico[off + 8], ico[off + 9], ico[off + 10], ico[off + 11]]) as usize;
            let data_off = u32::from_le_bytes([ico[off + 12], ico[off + 13], ico[off + 14], ico[off + 15]]) as usize;
            if data_off.checked_add(size).is_none_or(|end| end > ico.len()) || size < 40 {
                continue;
            }
            let hdr_size = u32::from_le_bytes([ico[data_off], ico[data_off + 1], ico[data_off + 2], ico[data_off + 3]]);
            if hdr_size != 40 {
                continue; // skip PNG-encoded 256px entries
            }
            let bpp = u16::from_le_bytes([ico[data_off + 14], ico[data_off + 15]]);
            if bpp != 32 {
                continue;
            }
            let diff = (w as i64 - preferred as i64).abs();
            if best.is_none_or(|b| diff < b.3) {
                best = Some((w, data_off, size, diff));
            }
        }
        let (dim, data_off, _, _) = best?;
        let px_off = data_off + 40;
        let px_bytes = (dim * dim * 4) as usize;
        if px_off + px_bytes > ico.len() {
            return None;
        }
        let mut rgba = vec![0u8; px_bytes];
        for y in 0..dim {
            let src_y = dim - 1 - y; // DIB is bottom-up
            for x in 0..dim {
                let s = px_off + ((src_y * dim + x) * 4) as usize;
                let d = ((y * dim + x) * 4) as usize;
                rgba[d] = ico[s + 2];     // R
                rgba[d + 1] = ico[s + 1]; // G
                rgba[d + 2] = ico[s];     // B
                rgba[d + 3] = ico[s + 3]; // A
            }
        }
        Some((rgba, dim, dim))
    }
}
