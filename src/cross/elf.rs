//! Разбор и обрезка отладочных сведений ELF64 для кросс-сборки под Linux.
//! Заменяет три вызова GNU objcopy, которые делает Microsoft.NETCore.Native.targets при StripSymbols=true:
//! `--only-keep-debug`, `--strip-debug --strip-unneeded` и `--add-gnu-debuglink`.
//! Загружаемые сегменты и все секции с флагом SHF_ALLOC остаются на прежних смещениях без единого изменения.

use std::io;
use std::path::Path;

const ELF_MAGIC: &[u8; 4] = b"\x7fELF";
const ELFCLASS64: u8 = 2;
const ELFDATA2LSB: u8 = 1;

const EHDR_SIZE: usize = 64;
const SHDR_SIZE: usize = 64;

const SHT_NULL: u32 = 0;
const SHT_PROGBITS: u32 = 1;
const SHT_SYMTAB: u32 = 2;
const SHT_STRTAB: u32 = 3;
const SHT_RELA: u32 = 4;
const SHT_NOTE: u32 = 7;
const SHT_NOBITS: u32 = 8;
const SHT_REL: u32 = 9;
const SHT_SYMTAB_SHNDX: u32 = 18;

const SHF_ALLOC: u64 = 0x2;
const SHF_INFO_LINK: u64 = 0x40;

#[derive(Clone)]
struct Header {
    phoff: u64,
    shoff: u64,
    phentsize: u16,
    phnum: u16,
    shentsize: u16,
    shnum: u16,
    shstrndx: u16,
}

#[derive(Clone)]
struct Section {
    name_off: u32,
    sh_type: u32,
    flags: u64,
    addr: u64,
    offset: u64,
    size: u64,
    link: u32,
    info: u32,
    addralign: u64,
    entsize: u64,
}

fn u16_le(data: &[u8], at: usize) -> io::Result<u16> {
    let bytes: [u8; 2] = data
        .get(at..at + 2)
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "truncated ELF64 file"))?
        .try_into()
        .unwrap();
    Ok(u16::from_le_bytes(bytes))
}

fn u32_le(data: &[u8], at: usize) -> io::Result<u32> {
    let bytes: [u8; 4] = data
        .get(at..at + 4)
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "truncated ELF64 file"))?
        .try_into()
        .unwrap();
    Ok(u32::from_le_bytes(bytes))
}

fn u64_le(data: &[u8], at: usize) -> io::Result<u64> {
    let bytes: [u8; 8] = data
        .get(at..at + 8)
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "truncated ELF64 file"))?
        .try_into()
        .unwrap();
    Ok(u64::from_le_bytes(bytes))
}

fn parse(data: &[u8]) -> io::Result<(Header, Vec<Section>)> {
    if data.len() < EHDR_SIZE || &data[0..4] != ELF_MAGIC {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "not an ELF binary",
        ));
    }
    if data[4] != ELFCLASS64 || data[5] != ELFDATA2LSB {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "only little-endian ELF64 binaries are supported",
        ));
    }
    let header = Header {
        phoff: u64_le(data, 32)?,
        shoff: u64_le(data, 40)?,
        phentsize: u16_le(data, 54)?,
        phnum: u16_le(data, 56)?,
        shentsize: u16_le(data, 58)?,
        shnum: u16_le(data, 60)?,
        shstrndx: u16_le(data, 62)?,
    };
    if header.shnum == 0 || usize::from(header.shentsize) != SHDR_SIZE {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "ELF64 file has no standard section header table",
        ));
    }
    let shoff = usize::try_from(header.shoff)
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "invalid e_shoff"))?;
    let mut sections = Vec::with_capacity(usize::from(header.shnum));
    for i in 0..usize::from(header.shnum) {
        let off = shoff
            .checked_add(i * SHDR_SIZE)
            .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "section offset overflow"))?;
        sections.push(Section {
            name_off: u32_le(data, off)?,
            sh_type: u32_le(data, off + 4)?,
            flags: u64_le(data, off + 8)?,
            addr: u64_le(data, off + 16)?,
            offset: u64_le(data, off + 24)?,
            size: u64_le(data, off + 32)?,
            link: u32_le(data, off + 40)?,
            info: u32_le(data, off + 44)?,
            addralign: u64_le(data, off + 48)?,
            entsize: u64_le(data, off + 56)?,
        });
    }
    Ok((header, sections))
}

fn section_bytes<'a>(data: &'a [u8], section: &Section) -> io::Result<&'a [u8]> {
    if section.sh_type == SHT_NOBITS || section.sh_type == SHT_NULL || section.size == 0 {
        return Ok(&[]);
    }
    let start = usize::try_from(section.offset)
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "invalid sh_offset"))?;
    let size = usize::try_from(section.size)
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "invalid sh_size"))?;
    let end = start
        .checked_add(size)
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "section range overflow"))?;
    data.get(start..end)
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "section lies past end of file"))
}

fn section_name(shstrtab: &[u8], off: u32) -> &str {
    let start = off as usize;
    if start >= shstrtab.len() {
        return "";
    }
    let rest = &shstrtab[start..];
    let len = rest.iter().position(|&b| b == 0).unwrap_or(rest.len());
    std::str::from_utf8(&rest[..len]).unwrap_or("")
}

fn write_shdr(out: &mut Vec<u8>, s: &Section) {
    out.extend_from_slice(&s.name_off.to_le_bytes());
    out.extend_from_slice(&s.sh_type.to_le_bytes());
    out.extend_from_slice(&s.flags.to_le_bytes());
    out.extend_from_slice(&s.addr.to_le_bytes());
    out.extend_from_slice(&s.offset.to_le_bytes());
    out.extend_from_slice(&s.size.to_le_bytes());
    out.extend_from_slice(&s.link.to_le_bytes());
    out.extend_from_slice(&s.info.to_le_bytes());
    out.extend_from_slice(&s.addralign.to_le_bytes());
    out.extend_from_slice(&s.entsize.to_le_bytes());
}

fn pad_to(out: &mut Vec<u8>, align: usize) {
    if align > 1 {
        let rem = out.len() % align;
        if rem != 0 {
            out.resize(out.len() + (align - rem), 0);
        }
    }
}

fn patch_ehdr(out: &mut [u8], shoff: u64, shnum: u16, shstrndx: u16) {
    out[40..48].copy_from_slice(&shoff.to_le_bytes());
    out[60..62].copy_from_slice(&shnum.to_le_bytes());
    out[62..64].copy_from_slice(&shstrndx.to_le_bytes());
}

/// Граница байтов, которые трогать нельзя: заголовок ELF, таблица сегментов, все сегменты PT_* и секции SHF_ALLOC.
fn fixed_prefix_end(data: &[u8], header: &Header, sections: &[Section]) -> io::Result<usize> {
    let mut end = EHDR_SIZE;
    if header.phnum > 0 {
        let phoff = usize::try_from(header.phoff)
            .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "invalid e_phoff"))?;
        let ph_size = usize::from(header.phnum) * usize::from(header.phentsize);
        end = end.max(phoff + ph_size);
        if usize::from(header.phentsize) >= 40 {
            for i in 0..usize::from(header.phnum) {
                let off = phoff + i * usize::from(header.phentsize);
                let p_offset = u64_le(data, off + 8)?;
                let p_filesz = u64_le(data, off + 32)?;
                if p_filesz > 0 {
                    let seg_end =
                        usize::try_from(p_offset.saturating_add(p_filesz)).unwrap_or(data.len());
                    end = end.max(seg_end);
                }
            }
        }
    }
    for s in sections {
        if (s.flags & SHF_ALLOC) != 0 && s.sh_type != SHT_NOBITS && s.size > 0 {
            let sec_end = usize::try_from(s.offset.saturating_add(s.size)).unwrap_or(data.len());
            end = end.max(sec_end);
        }
    }
    if end > data.len() {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "ELF64 segment extends past end of file",
        ));
    }
    Ok(end)
}

/// `--only-keep-debug`: оставляет отладочные секции, таблицу символов и заметки, переводя загружаемые секции в SHT_NOBITS.
pub fn only_keep_debug(data: &[u8]) -> io::Result<Vec<u8>> {
    let (header, mut sections) = parse(data)?;
    let ph_end = if header.phnum > 0 {
        let phoff = usize::try_from(header.phoff).unwrap_or(EHDR_SIZE);
        (phoff + usize::from(header.phnum) * usize::from(header.phentsize)).max(EHDR_SIZE)
    } else {
        EHDR_SIZE
    };
    if ph_end > data.len() {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "truncated program header table",
        ));
    }
    let kept_bytes: usize = sections
        .iter()
        .filter(|s| {
            s.sh_type != SHT_NULL
                && s.sh_type != SHT_NOBITS
                && ((s.flags & SHF_ALLOC) == 0 || s.sh_type == SHT_NOTE)
        })
        .map(|s| usize::try_from(s.size).unwrap_or(0) + 16)
        .sum();
    let mut out = Vec::with_capacity(ph_end + kept_bytes + sections.len() * SHDR_SIZE + 64);
    out.extend_from_slice(&data[..ph_end]);
    if header.phnum > 0 && usize::from(header.phentsize) >= 40 {
        let phoff = usize::try_from(header.phoff).unwrap_or(EHDR_SIZE);
        for i in 0..usize::from(header.phnum) {
            let off = phoff + i * usize::from(header.phentsize);
            let p_type = u32_le(&out, off)?;
            // PT_NOTE (4) остаётся с прежним размером (там BuildID), остальные сегменты пустеют, как у GNU objcopy.
            if p_type != 4 {
                out[off + 32..off + 40].copy_from_slice(&0u64.to_le_bytes());
            }
        }
    }
    for s in &mut sections {
        if s.sh_type == SHT_NULL {
            continue;
        }
        // Загружаемые секции кода и данных, кроме заметок (BuildID), становятся пустыми SHT_NOBITS:
        // индексы секций при этом не меняются, поэтому st_shndx в .symtab остаются верными.
        if (s.flags & SHF_ALLOC) != 0 && s.sh_type != SHT_NOTE {
            s.sh_type = SHT_NOBITS;
            continue;
        }
        let body = section_bytes(data, s)?;
        if !body.is_empty() {
            let align = usize::try_from(s.addralign).unwrap_or(1).clamp(1, 4096);
            pad_to(&mut out, align);
            s.offset = out.len() as u64;
            out.extend_from_slice(body);
        }
    }
    pad_to(&mut out, 8);
    let shoff = out.len() as u64;
    for s in &sections {
        write_shdr(&mut out, s);
    }
    patch_ehdr(&mut out, shoff, header.shnum, header.shstrndx);
    Ok(out)
}

/// `--strip-debug [--strip-unneeded]`: убирает отладочные секции, `.symtab` и `.strtab`, не двигая загружаемые сегменты.
pub fn strip_debug(data: &[u8]) -> io::Result<Vec<u8>> {
    let (header, sections) = parse(data)?;
    let shstrndx = usize::from(header.shstrndx);
    let shstrtab = sections
        .get(shstrndx)
        .map(|s| section_bytes(data, s))
        .transpose()?
        .unwrap_or(&[]);

    // Строковая таблица таблицы символов уходит вместе с .symtab.
    let mut symtab_strtabs = Vec::new();
    for s in &sections {
        if s.sh_type == SHT_SYMTAB {
            symtab_strtabs.push(s.link as usize);
        }
    }

    let mut keep = vec![false; sections.len()];
    for (i, s) in sections.iter().enumerate() {
        if i == 0 || i == shstrndx {
            keep[i] = true;
            continue;
        }
        if (s.flags & SHF_ALLOC) != 0 {
            keep[i] = true;
            continue;
        }
        let name = section_name(shstrtab, s.name_off);
        let drop = s.sh_type == SHT_SYMTAB
            || s.sh_type == SHT_SYMTAB_SHNDX
            || (s.sh_type == SHT_STRTAB && symtab_strtabs.contains(&i))
            || name.starts_with(".debug_")
            || name.starts_with(".zdebug_")
            || name == ".gdb_index";
        keep[i] = !drop;
    }

    let mut remap: Vec<Option<u32>> = vec![None; sections.len()];
    let mut kept_indices = Vec::new();
    for (i, &k) in keep.iter().enumerate() {
        if k {
            remap[i] = Some(kept_indices.len() as u32);
            kept_indices.push(i);
        }
    }

    let prefix_end = fixed_prefix_end(data, &header, &sections)?;
    let extra_bytes: usize = kept_indices
        .iter()
        .filter(|&&i| {
            i != 0
                && i != shstrndx
                && (sections[i].flags & SHF_ALLOC) == 0
                && sections[i].sh_type != SHT_NOBITS
        })
        .map(|&i| usize::try_from(sections[i].size).unwrap_or(0) + 16)
        .sum();
    let mut out = Vec::with_capacity(
        prefix_end + extra_bytes + shstrtab.len() + kept_indices.len() * SHDR_SIZE + 64,
    );
    out.extend_from_slice(&data[..prefix_end]);

    let mut new_shstrtab = vec![0u8];
    let mut new_sections = Vec::with_capacity(kept_indices.len());
    let new_shstrndx = remap[shstrndx]
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidData, "missing .shstrtab"))?
        as u16;

    for &old_i in &kept_indices {
        let mut s = sections[old_i].clone();
        if old_i != 0 {
            let name = section_name(shstrtab, s.name_off);
            s.name_off = new_shstrtab.len() as u32;
            new_shstrtab.extend_from_slice(name.as_bytes());
            new_shstrtab.push(0);
        }
        if s.link != 0 {
            s.link = remap.get(s.link as usize).copied().flatten().unwrap_or(0);
        }
        if ((s.flags & SHF_INFO_LINK) != 0 || s.sh_type == SHT_RELA || s.sh_type == SHT_REL)
            && s.info != 0
        {
            s.info = remap.get(s.info as usize).copied().flatten().unwrap_or(0);
        }
        // Незагружаемые оставшиеся секции (.comment, .gnu_debuglink и т. д.) дописываем после загружаемой части.
        if old_i != 0 && old_i != shstrndx && (s.flags & SHF_ALLOC) == 0 && s.sh_type != SHT_NOBITS
        {
            let body = section_bytes(data, &sections[old_i])?;
            let align = usize::try_from(s.addralign).unwrap_or(1).clamp(1, 4096);
            pad_to(&mut out, align);
            s.offset = out.len() as u64;
            s.size = body.len() as u64;
            out.extend_from_slice(body);
        }
        new_sections.push(s);
    }

    // Новая .shstrtab в конце файла перед таблицей заголовков секций.
    let shstr_slot = &mut new_sections[usize::from(new_shstrndx)];
    shstr_slot.offset = out.len() as u64;
    shstr_slot.size = new_shstrtab.len() as u64;
    out.extend_from_slice(&new_shstrtab);

    pad_to(&mut out, 8);
    let shoff = out.len() as u64;
    for s in &new_sections {
        write_shdr(&mut out, s);
    }
    let shnum = u16::try_from(new_sections.len())
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "too many ELF64 sections"))?;
    patch_ehdr(&mut out, shoff, shnum, new_shstrndx);
    Ok(out)
}

/// `--add-gnu-debuglink=<файл>`: дописывает секцию `.gnu_debuglink` с именем файла и его CRC-32.
#[cfg(test)]
pub fn add_gnu_debuglink(
    data: &[u8],
    debug_path: &Path,
    debug_bytes: &[u8],
) -> io::Result<Vec<u8>> {
    add_gnu_debuglink_crc(data, debug_path, crc32_ieee(debug_bytes))
}

/// Вариант `--add-gnu-debuglink` с уже посчитанным CRC-32, чтобы не держать весь `.dbg` в памяти.
pub fn add_gnu_debuglink_crc(data: &[u8], debug_path: &Path, crc: u32) -> io::Result<Vec<u8>> {
    let (header, mut sections) = parse(data)?;
    let shstrndx = usize::from(header.shstrndx);
    let old_shstrtab = sections
        .get(shstrndx)
        .map(|s| section_bytes(data, s))
        .transpose()?
        .unwrap_or(&[])
        .to_vec();

    let base_name = debug_path
        .file_name()
        .and_then(|n| n.to_str())
        .ok_or_else(|| io::Error::new(io::ErrorKind::InvalidInput, "invalid debuglink path"))?;

    // Формат GNU debuglink: имя с нулём, выравнивание нулями до 4 байт, IEEE CRC-32 (little-endian).
    let mut payload = Vec::with_capacity(base_name.len() + 8);
    payload.extend_from_slice(base_name.as_bytes());
    payload.push(0);
    while payload.len() % 4 != 0 {
        payload.push(0);
    }
    payload.extend_from_slice(&crc.to_le_bytes());

    // Копируем файл до старой таблицы заголовков (если она в конце), чтобы не копить пустоту.
    let old_shoff = usize::try_from(header.shoff).unwrap_or(data.len());
    let old_table_end = old_shoff.saturating_add(usize::from(header.shnum) * SHDR_SIZE);
    let prefix_end = fixed_prefix_end(data, &header, &sections)?;
    let base_len = if old_table_end == data.len() && old_shoff >= prefix_end {
        old_shoff
    } else {
        data.len()
    };

    // Добавляем имя `.gnu_debuglink` в копию .shstrtab в конце файла.
    let mut new_shstrtab = old_shstrtab;
    if new_shstrtab.is_empty() {
        new_shstrtab.push(0);
    }
    let link_name_off = new_shstrtab.len() as u32;
    new_shstrtab.extend_from_slice(b".gnu_debuglink\0");

    let mut out = Vec::with_capacity(
        base_len + payload.len() + new_shstrtab.len() + (sections.len() + 1) * SHDR_SIZE + 32,
    );
    out.extend_from_slice(&data[..base_len]);

    pad_to(&mut out, 4);
    let link_off = out.len() as u64;
    out.extend_from_slice(&payload);

    let shstr_off = out.len() as u64;
    out.extend_from_slice(&new_shstrtab);
    sections[shstrndx].offset = shstr_off;
    sections[shstrndx].size = new_shstrtab.len() as u64;

    // Если секция .gnu_debuglink уже была, обновляем её, иначе дописываем новую.
    if let Some(existing) = sections
        .iter_mut()
        .find(|s| section_name(&new_shstrtab, s.name_off) == ".gnu_debuglink")
    {
        existing.sh_type = SHT_PROGBITS;
        existing.flags = 0;
        existing.addr = 0;
        existing.offset = link_off;
        existing.size = payload.len() as u64;
        existing.addralign = 4;
    } else {
        sections.push(Section {
            name_off: link_name_off,
            sh_type: SHT_PROGBITS,
            flags: 0,
            addr: 0,
            offset: link_off,
            size: payload.len() as u64,
            link: 0,
            info: 0,
            addralign: 4,
            entsize: 0,
        });
    }

    pad_to(&mut out, 8);
    let shoff = out.len() as u64;
    for s in &sections {
        write_shdr(&mut out, s);
    }
    let shnum = u16::try_from(sections.len())
        .map_err(|_| io::Error::new(io::ErrorKind::InvalidData, "too many ELF64 sections"))?;
    patch_ehdr(&mut out, shoff, shnum, header.shstrndx);
    Ok(out)
}

/// Стандартная контрольная сумма IEEE 802.3 CRC-32, которой пользуется GNU objcopy для `.gnu_debuglink`.
#[cfg(test)]
pub fn crc32_ieee(bytes: &[u8]) -> u32 {
    let mut crc = libdeflater::Crc::new();
    crc.update(bytes);
    crc.sum()
}

/// Потоковый подсчёт IEEE CRC-32 файла без загрузки всего `.dbg` в память.
pub fn crc32_file(path: &Path) -> io::Result<u32> {
    use std::io::Read;
    let mut file = std::fs::File::open(path)?;
    let mut crc = libdeflater::Crc::new();
    let mut buf = vec![0u8; 1 << 18];
    loop {
        let n = file.read(&mut buf)?;
        if n == 0 {
            return Ok(crc.sum());
        }
        crc.update(&buf[..n]);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Собирает минимальный ELF64 с загружаемой секцией .text, .debug_info, .symtab, .strtab и .shstrtab.
    fn fake_elf() -> Vec<u8> {
        let mut buf = vec![0u8; EHDR_SIZE];
        buf[0..4].copy_from_slice(ELF_MAGIC);
        buf[4] = ELFCLASS64;
        buf[5] = ELFDATA2LSB;
        buf[6] = 1; // EV_CURRENT
        buf[58..60].copy_from_slice(&(SHDR_SIZE as u16).to_le_bytes());

        // .text (SHF_ALLOC)
        let text_off = buf.len() as u64;
        buf.extend_from_slice(&[0x90, 0xC3, 0x90, 0x90]);
        // .debug_info (не SHF_ALLOC)
        let dbg_off = buf.len() as u64;
        buf.extend_from_slice(b"FAKE_DWARF_INFO_12345678");
        // .symtab и .strtab
        let sym_off = buf.len() as u64;
        buf.extend_from_slice(&[0u8; 24]);
        let str_off = buf.len() as u64;
        buf.extend_from_slice(b"\0main\0");
        // .shstrtab
        let mut shstr = vec![0u8];
        let mut add = |name: &str| {
            let off = shstr.len() as u32;
            shstr.extend_from_slice(name.as_bytes());
            shstr.push(0);
            off
        };
        let n_text = add(".text");
        let n_dbg = add(".debug_info");
        let n_sym = add(".symtab");
        let n_str = add(".strtab");
        let n_shstr = add(".shstrtab");
        let shstr_off = buf.len() as u64;
        buf.extend_from_slice(&shstr);

        pad_to(&mut buf, 8);
        let shoff = buf.len() as u64;
        let sections = [
            Section {
                name_off: 0,
                sh_type: SHT_NULL,
                flags: 0,
                addr: 0,
                offset: 0,
                size: 0,
                link: 0,
                info: 0,
                addralign: 0,
                entsize: 0,
            },
            Section {
                name_off: n_text,
                sh_type: SHT_PROGBITS,
                flags: SHF_ALLOC | 0x4,
                addr: 0x1000,
                offset: text_off,
                size: 4,
                link: 0,
                info: 0,
                addralign: 16,
                entsize: 0,
            },
            Section {
                name_off: n_dbg,
                sh_type: SHT_PROGBITS,
                flags: 0,
                addr: 0,
                offset: dbg_off,
                size: 24,
                link: 0,
                info: 0,
                addralign: 1,
                entsize: 0,
            },
            Section {
                name_off: n_sym,
                sh_type: SHT_SYMTAB,
                flags: 0,
                addr: 0,
                offset: sym_off,
                size: 24,
                link: 4,
                info: 1,
                addralign: 8,
                entsize: 24,
            },
            Section {
                name_off: n_str,
                sh_type: SHT_STRTAB,
                flags: 0,
                addr: 0,
                offset: str_off,
                size: 6,
                link: 0,
                info: 0,
                addralign: 1,
                entsize: 0,
            },
            Section {
                name_off: n_shstr,
                sh_type: SHT_STRTAB,
                flags: 0,
                addr: 0,
                offset: shstr_off,
                size: shstr.len() as u64,
                link: 0,
                info: 0,
                addralign: 1,
                entsize: 0,
            },
        ];
        for s in &sections {
            write_shdr(&mut buf, s);
        }
        patch_ehdr(&mut buf, shoff, sections.len() as u16, 5);
        buf
    }

    #[test]
    fn crc32_matches_standard_check_value() {
        assert_eq!(crc32_ieee(b"123456789"), 0xCBF4_3926);
    }

    #[test]
    fn strip_only_keep_debug_and_debuglink_round_trip() {
        let original = fake_elf();
        let dbg = only_keep_debug(&original).unwrap();
        let (_, dbg_secs) = parse(&dbg).unwrap();
        assert_eq!(dbg_secs[1].sh_type, SHT_NOBITS);
        assert_eq!(dbg_secs[2].sh_type, SHT_PROGBITS);
        assert_eq!(
            section_bytes(&dbg, &dbg_secs[2]).unwrap(),
            b"FAKE_DWARF_INFO_12345678"
        );

        let stripped = strip_debug(&original).unwrap();
        let (hdr, secs) = parse(&stripped).unwrap();
        assert_eq!(secs.len(), 3); // NULL, .text, .shstrtab
        assert_eq!(secs[1].offset, EHDR_SIZE as u64);
        assert_eq!(
            section_bytes(&stripped, &secs[1]).unwrap(),
            &[0x90, 0xC3, 0x90, 0x90]
        );
        assert_eq!(hdr.shstrndx, 2);

        let linked = add_gnu_debuglink(&stripped, Path::new("/tmp/app.dbg"), &dbg).unwrap();
        let (hdr2, secs2) = parse(&linked).unwrap();
        let shstr = section_bytes(&linked, &secs2[usize::from(hdr2.shstrndx)]).unwrap();
        let dl = secs2
            .iter()
            .find(|s| section_name(shstr, s.name_off) == ".gnu_debuglink")
            .expect(".gnu_debuglink missing");
        let payload = section_bytes(&linked, dl).unwrap();
        assert!(payload.starts_with(b"app.dbg\0"));
        assert_eq!(payload.len(), 12); // "app.dbg\0" (8) + crc32 (4)
        let stored_crc = u32::from_le_bytes(payload[8..12].try_into().unwrap());
        assert_eq!(stored_crc, crc32_ieee(&dbg));
    }
}
