//! Reading and editing raw IPv4/IPv6 packets in place.
//!
//! This is a port of `TcpIpPacket`, `HotspotIpv6Policy` and `MinecraftHandshakeSplit` in
//! DpiBypass.Core; the reasons behind each rule are written down there. The two are held
//! together by `NativeTtlLoopTests`, which feeds both the same packets.

pub const TCP: u8 = 6;
pub const UDP: u8 = 17;

pub const FIN: u8 = 0x01;
pub const SYN: u8 = 0x02;
pub const RST: u8 = 0x04;
pub const PSH: u8 = 0x08;
pub const ACK: u8 = 0x10;
pub const URG: u8 = 0x20;
pub const CWR: u8 = 0x80;

/// Bytes a handshake's first segment carries.
const SPLIT: usize = 4;

pub fn be16(b: &[u8], at: usize) -> u16 {
    u16::from_be_bytes([b[at], b[at + 1]])
}

fn be32(b: &[u8], at: usize) -> u32 {
    u32::from_be_bytes([b[at], b[at + 1], b[at + 2], b[at + 3]])
}

fn put16(b: &mut [u8], at: usize, value: u16) {
    b[at..at + 2].copy_from_slice(&value.to_be_bytes());
}

/// How long the packet at the start of `b` says it is.
pub fn declared_length(b: &[u8]) -> Option<usize> {
    let length = match b.first()? >> 4 {
        4 if b.len() >= 20 => be16(b, 2) as usize,
        6 if b.len() >= 40 => 40 + be16(b, 4) as usize,
        _ => return None,
    };
    (length >= 20 && length <= b.len()).then_some(length)
}

/// Finds the transport header: `(is_ipv6, offset, end of the packet)`.
pub fn transport(b: &[u8], protocol: u8) -> Option<(bool, usize, usize)> {
    if b.len() < 20 {
        return None;
    }

    match b[0] >> 4 {
        4 => {
            let header = (b[0] & 0x0F) as usize * 4;
            let declared = be16(b, 2) as usize;
            if header < 20 || declared < header || declared > b.len() {
                return None;
            }
            // A later fragment has payload where the transport header would be.
            if be16(b, 6) & 0x3FFF != 0 || b[9] != protocol {
                return None;
            }
            Some((false, header, declared))
        }
        6 if b.len() >= 40 => {
            let payload = be16(b, 4) as usize;
            let end = 40 + payload;
            if payload == 0 || end > b.len() {
                return None;
            }
            let (mut next, mut at) = (b[6], 40);
            let mut extensions = 0;
            while next != protocol {
                if extensions >= 16 || at + 2 > end {
                    return None;
                }
                let length = match next {
                    0 | 43 | 60 | 135 => (b[at + 1] as usize + 1) * 8,
                    51 => (b[at + 1] as usize + 2) * 4,
                    _ => return None,
                };
                if length < 8 || at + length > end {
                    return None;
                }
                next = b[at];
                at += length;
                extensions += 1;
            }
            Some((true, at, end))
        }
        _ => None,
    }
}

#[derive(Debug, PartialEq, Eq, Clone, Copy)]
pub enum Ipv6 {
    /// It would show the operator a second source.
    Drop,
    /// Leaves the phone, so its hop limit is rewritten like any other.
    Forward,
    /// Stops at the phone; neighbour discovery is discarded unless it still says 255.
    ForwardOnLink,
}

pub fn ipv6_disposition(b: &[u8]) -> Ipv6 {
    if b.len() < 40 || b[0] >> 4 != 6 {
        return Ipv6::ForwardOnLink;
    }
    let link_scoped = if b[24] == 0xFF {
        matches!(b[25] & 0x0F, 1 | 2)
    } else {
        b[24] == 0xFE && b[25] & 0xC0 == 0x80
    };
    if link_scoped {
        Ipv6::ForwardOnLink
    } else if is_name_query(b, UDP) || is_name_query(b, TCP) {
        Ipv6::Forward
    } else {
        Ipv6::Drop
    }
}

fn is_name_query(b: &[u8], protocol: u8) -> bool {
    matches!(transport(b, protocol), Some((true, at, end)) if at + 4 <= end && matches!(be16(b, at + 2), 53 | 853))
}

/// Recomputes the IPv4 header checksum. IPv6 has none, so there it only validates.
pub fn refresh_ip_checksum(b: &mut [u8]) -> bool {
    if b.len() < 20 {
        return false;
    }
    if b[0] >> 4 == 6 {
        return b.len() >= 40;
    }
    let header = (b[0] & 0x0F) as usize * 4;
    if b[0] >> 4 != 4 || header < 20 || header > b.len() {
        return false;
    }
    put16(b, 10, 0);
    let mut sum: u32 = b[..header].chunks_exact(2).map(|w| u16::from_be_bytes([w[0], w[1]]) as u32).sum();
    while sum >> 16 != 0 {
        sum = (sum & 0xFFFF) + (sum >> 16);
    }
    put16(b, 10, !(sum as u16));
    true
}

struct Tcp {
    ipv6: bool,
    offset: usize,
    payload: usize,
    end: usize,
}

fn tcp(b: &[u8]) -> Option<Tcp> {
    let (ipv6, offset, end) = transport(b, TCP)?;
    if end < offset + 20 {
        return None;
    }
    let header = (b[offset + 12] >> 4) as usize * 4;
    if header < 20 || offset + header > end {
        return None;
    }
    Some(Tcp { ipv6, offset, payload: offset + header, end })
}

/// Splits the handshake that joins a Minecraft Java server: `(first, second, transfer)`.
pub fn split_minecraft_join(b: &[u8], guard: u8) -> Option<(Vec<u8>, Vec<u8>, bool)> {
    let tcp = tcp(b)?;
    let flags = b[tcp.offset + 13];
    let time_to_live = b[if tcp.ipv6 { 7 } else { 8 }];
    if time_to_live < guard || flags & ACK == 0 || flags & (SYN | FIN | RST | URG) != 0 {
        return None;
    }
    let intent = join_intent(&b[tcp.payload..tcp.end])?;
    Some((segment(b, &tcp, 0, SPLIT), segment(b, &tcp, SPLIT, tcp.end - tcp.payload - SPLIT), intent == 3))
}

fn segment(b: &[u8], tcp: &Tcp, from: usize, length: usize) -> Vec<u8> {
    let total = tcp.payload + length;
    let mut out = Vec::with_capacity(total);
    out.extend_from_slice(&b[..tcp.payload]);
    out.extend_from_slice(&b[tcp.payload + from..tcp.payload + from + length]);

    if tcp.ipv6 {
        put16(&mut out, 4, (total - 40) as u16);
    } else {
        put16(&mut out, 2, total as u16);
    }
    let sequence = be32(b, tcp.offset + 4).wrapping_add(from as u32);
    out[tcp.offset + 4..tcp.offset + 8].copy_from_slice(&sequence.to_be_bytes());
    if from != 0 {
        out[tcp.offset + 13] &= !CWR;
        if !tcp.ipv6 {
            put16(&mut out, 4, be16(b, 4).wrapping_add(1));
        }
    }
    // The driver's helper fills both checksums in before anything is sent.
    put16(&mut out, tcp.offset + 16, 0);
    out
}

/// Cuts a TCP packet larger than the line carries into the ones that would have left the
/// network card, so that one of them cannot hold the line for as long as forty.
pub fn split_large(b: &[u8], mtu: usize) -> Option<Vec<Vec<u8>>> {
    if b.len() <= mtu {
        return None;
    }
    let tcp = tcp(b)?;
    let room = mtu.checked_sub(tcp.payload).filter(|&room| room > 0)?;
    let payload = tcp.end - tcp.payload;
    let count = payload.div_ceil(room);
    Some((0..count).map(|i| {
        let from = i * room;
        let mut part = segment(b, &tcp, from, room.min(payload - from));
        if !tcp.ipv6 {
            put16(&mut part, 4, be16(b, 4).wrapping_add(i as u16));
        }
        if i + 1 < count {
            part[tcp.offset + 13] &= !(FIN | PSH);
        }
        part
    }).collect())
}

/// The handshake's next state when it leads into a login: 2 (login) or 3 (transfer).
pub fn join_intent(payload: &[u8]) -> Option<i32> {
    let mut at = 0;
    let length = varint(payload, &mut at)?;
    if !(7..=1030).contains(&length) || length as usize > payload.len() - at {
        return None;
    }
    let frame = &payload[at..at + length as usize];

    at = 0;
    if varint(frame, &mut at)? != 0 || varint(frame, &mut at)? == 0 {
        return None;
    }
    let host_length = varint(frame, &mut at)?;
    if !(1..=1020).contains(&host_length) || host_length as i64 > frame.len() as i64 - at as i64 - 3 {
        return None;
    }
    let host = std::str::from_utf8(&frame[at..at + host_length as usize]).ok()?;
    if host.encode_utf16().count() > 255 {
        return None;
    }
    at += host_length as usize;
    if be16(frame, at) == 0 {
        return None;
    }
    at += 2;
    let next = varint(frame, &mut at)?;
    (matches!(next, 2 | 3) && at == frame.len()).then_some(next)
}

fn varint(data: &[u8], at: &mut usize) -> Option<i32> {
    let mut value = 0;
    for shift in (0..35).step_by(7) {
        let current = *data.get(*at)?;
        *at += 1;
        if shift == 28 && current > 7 {
            return None;
        }
        value |= ((current & 0x7F) as i32) << shift;
        if current & 0x80 == 0 {
            return (shift == 0 || current != 0).then_some(value);
        }
    }
    None
}
