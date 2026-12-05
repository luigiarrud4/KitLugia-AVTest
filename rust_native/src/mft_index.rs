//! Indice persistente do MFT em disco + freshness via USN Journal
//! (o mesmo mecanismo do Everything):
//!
//! - 1o scan: le o $MFT inteiro e grava entries+pool de nomes em
//!   `%LOCALAPPDATA%\KitLugia\mftidx\<volume>.klmft` (~600 MB no C:).
//!   O arquivo e' so' a serializacao do VolumeData — NAO e' cache em
//!   RAM; na leitura e' memory-mapped.
//! - Scans seguintes: FSCTL_QUERY_USN_JOURNAL devolve o estado do
//!   journal; se o NextUsn nao avancou, nada mudou -> emite do indice.
//!   Se avancou, le o DELTA do journal (FSCTL_READ_USN_JOURNAL) e so'
//!   re-escaneia quando alguma mudanca toca a cadeia de pais de um dos
//!   prefixos varridos — cambios fora da area (ex.: Windows, outros
//!   diretorios) nao invalidam o indice.
//! - Journal indisponivel/estourado -> scan completo normal (nunca
//!   devolve resultado velho por engano).
//!
//! Formato do arquivo:
//!   header 64B: magic u64 | version u32 | rsv u32 | record_count u64
//!               | entries_count u64 | pool_len u64 | covered_usn u64
//!               | journal_id u64 | rsv 8B
//!   entries: entries_count x 32B (rec u32, parent u32, size u64,
//!            last_write u64, flags u16, name_off u32, name_len u16)
//!   pool:    pool_len x u16 LE (UTF-16, mesmos offsets de name_off)

use std::collections::HashSet;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::ptr;
use std::sync::atomic::{AtomicI32, Ordering};

use crate::feather_index::mapped::MappedFile;
use crate::mft::{
    Entry, ProgressFn, VolumeData, emit_blob, folder_sizes, open_handle, resolve_prefix_recs,
    scan_volume_data, volume_device,
};

const INDEX_MAGIC: u64 = 0x4B4C_4D49_4458_5231; // "KLMIDXR1"
const INDEX_VERSION: u32 = 1;
const HEADER_SIZE: usize = 64;
const ENTRY_SIZE: usize = 32;
const FSCTL_QUERY_USN_JOURNAL: u32 = 0x0009_00F4;
const FSCTL_READ_USN_JOURNAL: u32 = 0x0009_00BB;
const FRN_MASK: u64 = 0x0000_FFFF_FFFF_FFFF; // low 48 bits = MFT record
const JOURNAL_BUF: usize = 4 * 1024 * 1024;
const MAX_DELTA_RECORDS: usize = 4 * 1024 * 1024; // delta gigante -> rescan
// OR de todos os USN_REASON_* definidos pelo Windows: bits 0-2, 4-6,
// 8-24 e 31. O bit 24 (DESIRED_STORAGE_CLASS_CHANGE) e valido.
const USN_REASON_ALL_DEFINED: u32 = 0x81FF_FF77;

#[repr(C)]
#[allow(dead_code)] // layout Win32 passado inteiro para DeviceIoControl
struct ReadUsnJournalInput {
    start_usn: i64,
    reason_mask: u32,
    return_only_on_close: u32,
    timeout: u64,
    bytes_to_wait_for: u64,
    journal_id: u64,
}

// DeviceIoControl e CloseHandle sao APIs Win32 (WINAPI), portanto usam
// a convencao system tambem em builds x86; extern "C" divergia de mft.rs.
unsafe extern "system" {
    fn DeviceIoControl(
        h: isize,
        code: u32,
        inbuf: *const u8,
        inlen: u32,
        outbuf: *mut u8,
        outlen: u32,
        ret: *mut u32,
        ov: *mut u8,
    ) -> i32;
    fn CloseHandle(h: isize) -> i32;
    #[cfg(test)]
    fn GetLastError() -> u32;
}

// Normaliza a raiz do volume antes de virar nome de arquivo: "C:\\" e "C:"
// precisam mapear para o MESMO indice, senao cada caller (ScanAllVolumes
// passa "C:", FolderSizeMft passa "C:\\") gera um .klmft duplicado de ~600 MB.
fn normalize_root(root: &str) -> String {
    root.trim_end_matches(['\\', '/']).to_string()
}

fn index_dir() -> Option<PathBuf> {
    let base = std::env::var_os("LOCALAPPDATA")?;
    Some(PathBuf::from(base).join("KitLugia").join("mftidx"))
}

fn index_path_in(dir: &Path, root: &str) -> PathBuf {
    let safe: String = normalize_root(root)
        .chars()
        .map(|c| if c.is_ascii_alphanumeric() { c } else { '_' })
        .collect();
    dir.join(format!("{safe}.klmft"))
}

// Remove indices legados que foram gravados com uma variante diferente da
// raiz (ex.: "C__.klmft" ao lado de "C_.klmft") para nao deixar duplicatas
// orfas ocupando centenas de MB. So' apaga arquivos cujo nome saneado bate
// com uma das variantes da raiz atual e que nao seja o arquivo canonico.
fn cleanup_legacy_index_files_in(dir: &Path, root: &str, canonical: &Path) {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    let canonical_name = match canonical.file_name().and_then(|n| n.to_str()) {
        Some(n) => n.to_string(),
        None => return,
    };
    let trimmed = normalize_root(root);
    let variants = [root.to_string(), trimmed.clone(), format!("{}\\", trimmed)];
    let mut legacy_names: HashSet<String> = HashSet::new();
    for v in &variants {
        let safe: String = v
            .chars()
            .map(|c| if c.is_ascii_alphanumeric() { c } else { '_' })
            .collect();
        legacy_names.insert(format!("{safe}.klmft"));
    }
    for entry in entries.flatten() {
        let name = entry.file_name();
        let Some(name_str) = name.to_str() else {
            continue;
        };
        if !name_str.ends_with(".klmft") || name_str == canonical_name {
            continue;
        }
        if legacy_names.contains(name_str) {
            let _ = std::fs::remove_file(entry.path());
        }
    }
}

struct JournalState {
    id: u64,
    first_usn: u64,
    next_usn: u64,
}

// FSCTL_QUERY_USN_JOURNAL: USN_JOURNAL_DATA = 7 x DWORDLONG.
// Retorna None se o volume nao tiver journal ou o ioctl falhar.
fn query_usn_journal(h: isize) -> Option<JournalState> {
    let mut buf = [0u8; 56];
    let mut ret: u32 = 0;
    let ok = unsafe {
        DeviceIoControl(
            h,
            FSCTL_QUERY_USN_JOURNAL,
            ptr::null(),
            0,
            buf.as_mut_ptr(),
            buf.len() as u32,
            &mut ret,
            ptr::null_mut(),
        )
    };
    if ok == 0 || ret < 40 {
        return None;
    }
    Some(JournalState {
        id: le_u64(&buf, 0),
        // FirstUsn (offset 8) is the first actual record boundary. The
        // LowestValidUsn field can precede it and is not a readable record.
        first_usn: le_u64(&buf, 8),
        next_usn: le_u64(&buf, 16),
    })
}

// Le os registros do journal a partir de start_usn ate end_usn
// (inclusivo). Devolve (frn_rec, parent_rec) por registro — so' os
// campos necessarios para a invalidacao. None = falha de leitura.
fn read_journal_delta(h: isize, journal_id: u64, start: u64, end: u64) -> Option<Vec<(u64, u64)>> {
    let mut out = Vec::new();
    let mut cursor = start;
    let mut buffer = vec![0u8; JOURNAL_BUF];

    while cursor < end {
        // READ_USN_JOURNAL_DATA_V0: StartUsn (i64), ReasonMask (u32),
        // ReturnOnlyOnClose (u32), Timeout (u64), BytesToWaitFor (u64),
        // UsnJournalID (u64) = 40 bytes.
        let Ok(start_usn) = i64::try_from(cursor) else {
            return None;
        };
        let input = ReadUsnJournalInput {
            start_usn,
            reason_mask: USN_REASON_ALL_DEFINED,
            return_only_on_close: 0,
            timeout: 0,
            bytes_to_wait_for: 0,
            journal_id,
        };

        let mut ret: u32 = 0;
        let ok = unsafe {
            DeviceIoControl(
                h,
                FSCTL_READ_USN_JOURNAL,
                (&input as *const ReadUsnJournalInput).cast(),
                std::mem::size_of::<ReadUsnJournalInput>() as u32,
                buffer.as_mut_ptr(),
                buffer.len() as u32,
                &mut ret,
                ptr::null_mut(),
            )
        };
        if ok == 0 || ret < 8 {
            #[cfg(test)]
            eprintln!(
                "FSCTL_READ_USN_JOURNAL failed: ok={ok} ret={ret} win32={}",
                unsafe { GetLastError() }
            );
            return None;
        }
        let buf = &buffer[..ret as usize];
        let next = le_u64(buf, 0);
        if next <= cursor {
            // O caller pediu um delta ate `end`. Se o driver nao avancou,
            // nao temos como provar que todo o intervalo foi lido: forcar
            // scan completo em vez de aceitar um indice potencialmente velho.
            return None;
        }

        // Registros comecam no offset 8. RecordLength@0, Major@4.
        let mut off = 8usize;
        while off + 8 <= buf.len() {
            let len = le_u32(buf, off) as usize;
            if len < 8
                || off
                    .checked_add(len)
                    .is_none_or(|record_end| record_end > buf.len())
            {
                // DeviceIoControl deve devolver registros completos. Ignorar
                // um registro truncado poderia perder justamente a mudanca
                // que invalida um dos prefixos indexados.
                return None;
            }
            let major = le_u16(buf, off + 4);
            let (frn, parent) = match major {
                2 if len >= 60 => (le_u64(buf, off + 8), le_u64(buf, off + 16)),
                // V3 usa identificadores de 128 bits. O índice MFT abaixo
                // trabalha com FRNs NTFS de 64 bits; aceitar silenciosamente
                // a metade baixa de um ID ReFS poderia colidir e deixar um
                // prefixo desatualizado. Só aceitamos V3 quando as metades
                // altas de ambos os IDs são zero.
                3 if len >= 76 && le_u64(buf, off + 16) == 0 && le_u64(buf, off + 32) == 0 => {
                    (le_u64(buf, off + 8), le_u64(buf, off + 24))
                }
                // V3 com IDs de 128 bits e V4 (extents) exigem parsers e
                // indexação próprios; qualquer um força scan completo.
                _ => return None,
            };
            out.push((frn & FRN_MASK, parent & FRN_MASK));
            if out.len() > MAX_DELTA_RECORDS {
                return None; // delta gigante: mais barato re-escanear
            }
            off += len;
        }
        if off != buf.len() {
            return None; // bytes residuais nao formam um cabecalho completo
        }
        cursor = next;
        if next >= end {
            break;
        }
    }
    Some(out)
}

fn le_u16(b: &[u8], off: usize) -> u16 {
    u16::from_le_bytes([b[off], b[off + 1]])
}
fn le_u32(b: &[u8], off: usize) -> u32 {
    u32::from_le_bytes(b[off..off + 4].try_into().unwrap_or([0; 4]))
}
fn le_u64(b: &[u8], off: usize) -> u64 {
    u64::from_le_bytes(b[off..off + 8].try_into().unwrap_or([0; 8]))
}

// Reconstroi start (CSR) e rec_to_idx — mesma logica do fim de
// scan_volume_data, so' que sobre dados vindos do disco.
fn rebuild_indices(entries: &[Entry], record_count: usize) -> Option<(Vec<u32>, Vec<i32>)> {
    if record_count == 0 || record_count > (u32::MAX as usize) {
        return None;
    }
    let mut cnt = vec![0u32; record_count + 1];
    for e in entries {
        let p = e.parent as usize;
        if p < record_count {
            cnt[p + 1] += 1;
        }
    }
    let mut start = vec![0u32; record_count + 1];
    let mut acc: u64 = 0;
    for i in 0..record_count {
        acc += cnt[i] as u64;
        if acc > u32::MAX as u64 {
            return None;
        }
        start[i + 1] = acc as u32;
    }
    let mut rec_to_idx = vec![-1i32; record_count];
    for (i, e) in entries.iter().enumerate() {
        if (e.rec as usize) < record_count {
            rec_to_idx[e.rec as usize] = i as i32;
        }
    }
    Some((start, rec_to_idx))
}

struct IndexHeader {
    covered_usn: u64,
    journal_id: u64,
    record_count: usize,
    entries_count: usize,
    pool_len: usize,
}

fn read_header(map: &MappedFile) -> Option<IndexHeader> {
    let b = map.as_slice();
    if b.len() < HEADER_SIZE {
        return None;
    }
    if le_u64(b, 0) != INDEX_MAGIC || le_u32(b, 8) != INDEX_VERSION {
        return None;
    }
    let record_count = usize::try_from(le_u64(b, 16)).ok()?;
    let entries_count = usize::try_from(le_u64(b, 24)).ok()?;
    let pool_len = usize::try_from(le_u64(b, 32)).ok()?;
    let covered_usn = le_u64(b, 40);
    let journal_id = le_u64(b, 48);
    let entries_off = HEADER_SIZE;
    let pool_off = entries_off.checked_add(entries_count.checked_mul(ENTRY_SIZE)?)?;
    let expected = pool_off.checked_add(pool_len.checked_mul(2)?)?;
    // O record_count controla arrays densos (CSR e rec->idx). Limitar pelo
    // mesmo teto do scanner MFT evita que um header local corrompido provoque
    // alocacoes de dezenas de GB antes de qualquer validacao das entradas.
    if record_count == 0 || record_count > 64 * 1024 * 1024 {
        return None;
    }
    if b.len() != expected || entries_count > i32::MAX as usize || pool_len > i32::MAX as usize {
        return None;
    }
    Some(IndexHeader {
        covered_usn,
        journal_id,
        record_count,
        entries_count,
        pool_len,
    })
}

// Le o arquivo inteiro para Vecs nativos. O mmap evita re-ler do disco,
// mas o VolumeData e' consumido como Vec de qualquer forma.
fn load_index(path: &Path) -> Option<(IndexHeader, VolumeData)> {
    let map = MappedFile::open(path).ok()?;
    let header = read_header(&map)?;
    let b = map.as_slice();
    let entries_off = HEADER_SIZE;
    let pool_off = entries_off + header.entries_count * ENTRY_SIZE;

    let mut entries = Vec::with_capacity(header.entries_count);
    for i in 0..header.entries_count {
        let o = entries_off + i * ENTRY_SIZE;
        entries.push(Entry {
            rec: le_u32(b, o),
            parent: le_u32(b, o + 4),
            size: le_u64(b, o + 8),
            last_write: le_u64(b, o + 16),
            flags: le_u16(b, o + 24),
            name_off: le_u32(b, o + 26),
            name_len: le_u16(b, o + 30),
            name_rank: 0,
        });
    }
    let mut pool = Vec::with_capacity(header.pool_len);
    for i in 0..header.pool_len {
        pool.push(le_u16(b, pool_off + i * 2));
    }

    // O arquivo persistente pode estar truncado/corrompido por desligamento,
    // disco ou edicao externa. Validar ordenacao e offsets antes de reconstruir
    // os indices: emit_blob assume filhos contiguos por (parent, rec).
    let mut previous: Option<(u32, u32)> = None;
    for e in &entries {
        if e.rec as usize >= header.record_count
            || e.parent as usize >= header.record_count
            || e.name_off as usize > pool.len()
            || e.name_len as usize > pool.len().saturating_sub(e.name_off as usize)
        {
            return None;
        }
        let key = (e.parent, e.rec);
        if previous.is_some_and(|p| p > key) {
            return None;
        }
        previous = Some(key);
    }
    let (start, rec_to_idx) = rebuild_indices(&entries, header.record_count)?;
    let record_count = header.record_count;
    Some((
        header,
        VolumeData {
            entries,
            pool,
            start,
            rec_to_idx,
            record_count,
        },
    ))
}

fn write_index(path: &Path, data: &VolumeData, journal: &JournalState) -> std::io::Result<()> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let tmp = path.with_extension("tmp");
    // BufWriter obrigatorio: sem ele cada write_all(32B) virava um
    // WriteFile — 4 milhoes de syscalls = ~50s so' pra gravar o indice.
    let file = std::fs::File::create(&tmp)?;
    let mut f = std::io::BufWriter::with_capacity(1 << 20, file);

    let mut header = [0u8; HEADER_SIZE];
    header[0..8].copy_from_slice(&INDEX_MAGIC.to_le_bytes());
    header[8..12].copy_from_slice(&INDEX_VERSION.to_le_bytes());
    header[16..24].copy_from_slice(&(data.record_count as u64).to_le_bytes());
    header[24..32].copy_from_slice(&(data.entries.len() as u64).to_le_bytes());
    header[32..40].copy_from_slice(&(data.pool.len() as u64).to_le_bytes());
    header[40..48].copy_from_slice(&journal.next_usn.to_le_bytes());
    header[48..56].copy_from_slice(&journal.id.to_le_bytes());
    f.write_all(&header)?;

    let mut rec = [0u8; ENTRY_SIZE];
    for e in &data.entries {
        rec[0..4].copy_from_slice(&e.rec.to_le_bytes());
        rec[4..8].copy_from_slice(&e.parent.to_le_bytes());
        rec[8..16].copy_from_slice(&e.size.to_le_bytes());
        rec[16..24].copy_from_slice(&e.last_write.to_le_bytes());
        rec[24..26].copy_from_slice(&e.flags.to_le_bytes());
        rec[26..30].copy_from_slice(&e.name_off.to_le_bytes());
        rec[30..32].copy_from_slice(&e.name_len.to_le_bytes());
        f.write_all(&rec)?;
    }
    // Alvos Windows sao little-endian: o pool pode ir como bytes crus.
    if !data.pool.is_empty() {
        let bytes = unsafe {
            std::slice::from_raw_parts(data.pool.as_ptr() as *const u8, data.pool.len() * 2)
        };
        f.write_all(bytes)?;
    }
    f.flush()?;
    f.get_ref().sync_all()?;
    drop(f);
    std::fs::rename(&tmp, path)?;
    Ok(())
}

// Anda a cadeia de pais de `start_rec` (record number) subindo ate a
// raiz. Devolve true se algum ancestral (ou o proprio record) esta num
// dos prefix_recs — ou seja, a mudanca aconteceu dentro da area varrida.
fn ancestors_hit_prefix(data: &VolumeData, start_rec: u64, prefix_set: &HashSet<u32>) -> bool {
    let mut cur = start_rec & FRN_MASK;
    for _ in 0..256 {
        if cur >= data.record_count as u64 {
            return false;
        }
        if prefix_set.contains(&(cur as u32)) {
            return true;
        }
        let idx = data.rec_to_idx[cur as usize];
        if idx < 0 {
            return false;
        }
        let e = &data.entries[idx as usize];
        let parent = e.parent as u64;
        if parent == cur {
            return false; // self-parent (raiz) — ja foi checado acima
        }
        cur = parent;
    }
    false
}

/// Scan com indice persistente. Qualquer duvida (journal off, delta
/// grande, IO falho, indice corrompido) cai no scan completo — o pior
/// caso e' o comportamento antigo, nunca resultado velho.
pub(crate) fn scan_volume_indexed(
    root: &str,
    prefixes: &[Vec<u16>],
    progress: ProgressFn,
) -> Result<Vec<u8>, i32> {
    scan_volume_indexed_at(root, prefixes, progress, None)
}

/// Export interno do resultado agregado: retorna um i64 por prefixo (-1 se
/// nao localizado), sem serializar centenas de MB de entradas MFT.
pub(crate) fn scan_folder_sizes_indexed(
    root: &str,
    prefixes: &[Vec<u16>],
    progress: ProgressFn,
) -> Result<Vec<i64>, i32> {
    scan_folder_sizes_indexed_at(root, prefixes, progress, None)
}

fn scan_folder_sizes_indexed_at(
    root: &str,
    prefixes: &[Vec<u16>],
    progress: ProgressFn,
    dir_override: Option<&Path>,
) -> Result<Vec<i64>, i32> {
    let device = volume_device(root);
    let h = open_handle(&device)?;
    let journal = query_usn_journal(h);
    unsafe { CloseHandle(h) };
    let Some(journal) = journal else {
        let data = scan_volume_data(root, progress)?;
        return Ok(folder_sizes(&data, prefixes));
    };
    let Some(dir) = dir_override.map(Path::to_path_buf).or_else(index_dir) else {
        let data = scan_volume_data(root, progress)?;
        return Ok(folder_sizes(&data, prefixes));
    };
    let path = index_path_in(&dir, root);
    cleanup_legacy_index_files_in(&dir, root, &path);
    let loaded = load_index(&path);
    if loaded.is_none() {
        if let Ok(meta) = std::fs::metadata(&path) {
            if meta.len() > 0 {
                let _ = std::fs::remove_file(&path);
            }
        }
    }

    if let Some((header, data)) = loaded {
        if header.journal_id == journal.id {
            let fresh = if header.covered_usn >= journal.next_usn {
                true
            } else if header.covered_usn < journal.first_usn {
                false
            } else {
                let delta = match open_handle(&device) {
                    Ok(h2) => {
                        let delta = read_journal_delta(
                            h2,
                            journal.id,
                            header.covered_usn,
                            journal.next_usn,
                        );
                        unsafe { CloseHandle(h2) };
                        delta
                    }
                    Err(_) => None,
                };
                match delta {
                    Some(records) => {
                        let roots = resolve_prefix_recs(&data, prefixes);
                        let set: HashSet<u32> = roots
                            .into_iter()
                            .filter(|r| *r != crate::mft::PREFIX_NOT_FOUND)
                            .collect();
                        !records.into_iter().any(|(frn, parent)| {
                            ancestors_hit_prefix(&data, frn, &set)
                                || ancestors_hit_prefix(&data, parent, &set)
                        })
                    }
                    None => false,
                }
            };
            if fresh {
                if let Some(cb) = progress {
                    unsafe { cb(1, 0, 0) };
                }
                return Ok(folder_sizes(&data, prefixes));
            }
        }
    }

    let data = scan_volume_data(root, progress)?;
    let sizes = folder_sizes(&data, prefixes);
    let _ = write_index(&path, &data, &journal);
    Ok(sizes)
}

/// `dir_override` existe para os testes: aponta os `.klmft` para um diretorio
/// temporario em vez de `%LOCALAPPDATA%\KitLugia\mftidx`.
fn load_or_scan_volume_data_at(
    root: &str,
    prefixes: &[Vec<u16>],
    progress: ProgressFn,
    dir_override: Option<&Path>,
) -> Result<VolumeData, i32> {
    let device = volume_device(root);
    let h = match open_handle(&device) {
        Ok(h) => h,
        Err(code) => return Err(code),
    };
    let journal = query_usn_journal(h);
    unsafe {
        CloseHandle(h);
    }
    let Some(journal) = journal else {
        // Sem journal: nao da' pra provar frescor -> scan puro.
        return scan_volume_data(root, progress);
    };
    let Some(dir) = dir_override.map(|d| d.to_path_buf()).or_else(index_dir) else {
        return scan_volume_data(root, progress);
    };
    let path = index_path_in(&dir, root);

    // Descarta indices orfos de variantes antigas da raiz (ex.: C__.klmft
    // convivendo com C_.klmft).
    cleanup_legacy_index_files_in(&dir, root, &path);

    // Carrega UMA vez: um arquivo que nao satisfaz o proprio cabecalho (o
    // D_.klmft antigo, por exemplo) volta None e e' apagado em vez de ficar
    // ocupando disco e sendo rejeitado em todo scan.
    let loaded = load_index(&path);
    if loaded.is_none() {
        if let Ok(meta) = std::fs::metadata(&path) {
            if meta.len() > 0 {
                let _ = std::fs::remove_file(&path);
            }
        }
    }

    if let Some((header, data)) = loaded {
        if header.journal_id == journal.id {
            let fresh = if header.covered_usn >= journal.next_usn {
                true // nada foi escrito desde o ultimo scan
            } else if header.covered_usn < journal.first_usn {
                false // journal ja cobriu o periodo — delta indisponivel
            } else {
                // Delta disponivel: le as mudancas e verifica se tocam
                // as areas dos prefixos.
                let h2 = match open_handle(&device) {
                    Ok(h) => h,
                    Err(_) => isize::MAX, // forca rescan abaixo
                };
                let delta = if h2 != isize::MAX {
                    let d =
                        read_journal_delta(h2, journal.id, header.covered_usn, journal.next_usn);
                    unsafe {
                        CloseHandle(h2);
                    }
                    d
                } else {
                    None
                };
                match delta {
                    Some(recs) => {
                        let prefix_recs = resolve_prefix_recs(&data, prefixes);
                        let prefix_set: HashSet<u32> = prefix_recs
                            .iter()
                            .copied()
                            .filter(|r| *r != crate::mft::PREFIX_NOT_FOUND)
                            .collect();
                        let mut touched = false;
                        for (frn, parent) in recs {
                            if ancestors_hit_prefix(&data, frn, &prefix_set)
                                || ancestors_hit_prefix(&data, parent, &prefix_set)
                            {
                                touched = true;
                                break;
                            }
                        }
                        !touched
                    }
                    None => false,
                }
            };
            if fresh {
                if let Some(cb) = progress {
                    unsafe { cb(1, 0, 0) };
                }
                return Ok(data);
            }
        }
    }

    // Miss/stale: scan completo e regrava o indice.
    let data = scan_volume_data(root, progress)?;
    let _ = write_index(&path, &data, &journal);
    Ok(data)
}

fn scan_volume_indexed_at(
    root: &str,
    prefixes: &[Vec<u16>],
    progress: ProgressFn,
    dir_override: Option<&Path>,
) -> Result<Vec<u8>, i32> {
    let data = load_or_scan_volume_data_at(root, prefixes, progress, dir_override)?;
    emit_blob(&data, prefixes)
}

// Compact result returned to C#: no MFT entry array or name pool crosses the
// FFI boundary. The offsets address UTF-16 code units in `strings`.
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct PortableCandidateRaw {
    pub prefix_index: u32,
    pub exe_top_count: u32,
    pub non_installer_exe_count: u32,
    pub dll_count: u32,
    pub file_count: u32,
    pub flags: u32, // bit 0 = has uninstaller, bit 1 = has config file
    pub total_bytes: u64,
    pub main_exe_size: u64,
    pub last_write: u64,
    pub folder_name_offset: u32,
    pub folder_name_len: u32,
    pub main_exe_offset: u32,
    pub main_exe_len: u32,
}

#[repr(C)]
pub struct PortableCandidateResultRaw {
    pub entries: *mut PortableCandidateRaw,
    pub entries_len: usize,
    pub strings: *mut u16,
    pub strings_len: usize,
    pub prefix_status: *mut i32,
    pub prefix_count: usize,
    pub status: i32, // 0 = complete, -3 = cancelled (partial results retained)
}

struct PortableCandidateOwned {
    raw: PortableCandidateRaw,
    folder_name: String,
    main_exe_relative: String,
}

fn read_wide_string(ptr: *const u16) -> Option<String> {
    if ptr.is_null() {
        return None;
    }
    let mut value = Vec::new();
    for i in 0..32768usize {
        let unit = unsafe { *ptr.add(i) };
        if unit == 0 {
            return String::from_utf16(&value).ok();
        }
        value.push(unit);
    }
    None
}

fn parse_prefix_paths(value: &str) -> Vec<Vec<u16>> {
    let mut result = Vec::new();
    for raw in value.split(';') {
        let mut path = Vec::new();
        for component in raw.split('/') {
            if !component.is_empty() {
                path.extend(component.encode_utf16());
                path.push(b'/' as u16);
            }
        }
        if !path.is_empty() {
            path.pop();
        }
        result.push(path);
    }
    if result.is_empty() {
        result.push(Vec::new());
    }
    result
}

fn parse_name_set(value: &str) -> HashSet<String> {
    value
        .split(';')
        .filter(|s| !s.is_empty())
        .map(str::to_string)
        .collect()
}

fn entry_name(data: &VolumeData, entry: &Entry) -> String {
    let start = entry.name_off as usize;
    let end = start.saturating_add(entry.name_len as usize);
    data.pool
        .get(start..end)
        .map(String::from_utf16_lossy)
        .unwrap_or_default()
}

fn portable_children(data: &VolumeData, rec: u32) -> Option<&[Entry]> {
    let rec = rec as usize;
    let start = *data.start.get(rec + 1)? as usize;
    let end = *data.start.get(rec + 2)? as usize;
    if start > end || end > data.entries.len() {
        return None;
    }
    Some(&data.entries[start..end])
}

fn portable_skip_name(name: &str, names: &HashSet<String>) -> bool {
    name.starts_with('.') || names.iter().any(|n| n.eq_ignore_ascii_case(name))
}

fn portable_is_installer(name: &str) -> bool {
    [
        "setup",
        "install",
        "uninstall",
        "vcredist",
        "dotnet",
        "dxsetup",
        "directx",
        "oemsetup",
        "autorun",
    ]
    .iter()
    .any(|prefix| {
        name.get(..prefix.len())
            .is_some_and(|head| head.eq_ignore_ascii_case(prefix))
    })
}

fn portable_is_config(name: &str) -> bool {
    name.eq_ignore_ascii_case("appsettings.json")
        || name.eq_ignore_ascii_case("settings.ini")
        || name.to_ascii_lowercase().ends_with(".conf")
}

fn portable_cancelled(cancel: *const AtomicI32) -> bool {
    !cancel.is_null() && unsafe { (*cancel).load(Ordering::Relaxed) != 0 }
}

fn analyze_portable_candidate(
    data: &VolumeData,
    prefix_index: usize,
    rec: u32,
    folder_name: String,
    subtree_skip: &HashSet<String>,
    cancel: *const AtomicI32,
) -> Option<PortableCandidateOwned> {
    let mut exe_top_count = 0u32;
    let mut non_installer_exe_count = 0u32;
    let mut dll_count = 0u32;
    let mut file_count = 0u32;
    let mut total_bytes = 0u64;
    let mut main_exe_size = 0u64;
    let mut main_exe_relative = String::new();
    let mut has_uninstaller = false;
    let mut has_config = false;

    let mut stack = vec![(rec, 0usize, String::new())];
    while let Some((current_rec, depth, relative_dir)) = stack.pop() {
        if depth > 10 || portable_cancelled(cancel) {
            if portable_cancelled(cancel) {
                return None;
            }
            continue;
        }
        let children = portable_children(data, current_rec)?;
        for child in children {
            if child.flags & (0x2 | 0x4) != 0 {
                continue;
            }
            let name = entry_name(data, child);
            if name.is_empty() {
                continue;
            }
            if child.flags & 0x1 != 0 {
                if portable_skip_name(&name, subtree_skip) {
                    continue;
                }
                let next_relative = if relative_dir.is_empty() {
                    format!("{name}\\")
                } else {
                    format!("{relative_dir}{name}\\")
                };
                stack.push((child.rec, depth + 1, next_relative));
                continue;
            }

            total_bytes = total_bytes.saturating_add(child.size);
            file_count = file_count.saturating_add(1);
            if name.to_ascii_lowercase().ends_with(".dll") {
                dll_count = dll_count.saturating_add(1);
            } else if name.to_ascii_lowercase().ends_with(".exe") {
                if depth == 0 {
                    exe_top_count = exe_top_count.saturating_add(1);
                }
                if name
                    .get(..5)
                    .is_some_and(|head| head.eq_ignore_ascii_case("unins"))
                {
                    has_uninstaller = true;
                }
                if !portable_is_installer(&name) {
                    non_installer_exe_count = non_installer_exe_count.saturating_add(1);
                    if child.size > main_exe_size {
                        main_exe_size = child.size;
                        main_exe_relative = if relative_dir.is_empty() {
                            name.clone()
                        } else {
                            format!("{relative_dir}{name}")
                        };
                    }
                }
            }
            if portable_is_config(&name) {
                has_config = true;
            }
        }
    }

    let self_idx = data.rec_to_idx.get(rec as usize).copied().unwrap_or(-1);
    let last_write = if self_idx >= 0 {
        data.entries
            .get(self_idx as usize)
            .map(|e| e.last_write)
            .unwrap_or(0)
    } else {
        0
    };
    let flags = (has_uninstaller as u32) | ((has_config as u32) << 1);
    Some(PortableCandidateOwned {
        raw: PortableCandidateRaw {
            prefix_index: prefix_index as u32,
            exe_top_count,
            non_installer_exe_count,
            dll_count,
            file_count,
            flags,
            total_bytes,
            main_exe_size,
            last_write,
            ..PortableCandidateRaw::default()
        },
        folder_name,
        main_exe_relative,
    })
}

fn build_portable_candidates(
    data: &VolumeData,
    prefixes: &[Vec<u16>],
    excluded_names: &HashSet<String>,
    subtree_skip: &HashSet<String>,
    cancel: *const AtomicI32,
    progress: ProgressFn,
) -> (Vec<PortableCandidateOwned>, Vec<i32>, bool) {
    let prefix_recs = resolve_prefix_recs(data, prefixes);
    let mut prefix_status = Vec::with_capacity(prefix_recs.len());
    let mut top_level = Vec::<(usize, u32, String)>::new();
    for (prefix_index, prefix_rec) in prefix_recs.iter().copied().enumerate() {
        if prefix_rec == crate::mft::PREFIX_NOT_FOUND
            || portable_children(data, prefix_rec).is_none()
        {
            prefix_status.push(0);
            continue;
        }
        prefix_status.push(1);
        for child in portable_children(data, prefix_rec).unwrap_or_default() {
            if child.flags & (0x2 | 0x4) != 0 || child.flags & 0x1 == 0 {
                continue;
            }
            let name = entry_name(data, child);
            if name.is_empty() || portable_skip_name(&name, excluded_names) {
                continue;
            }
            top_level.push((prefix_index, child.rec, name));
        }
    }

    let total = top_level.len() as u64;
    let mut candidates = Vec::new();
    let mut cancelled = false;
    for (index, (prefix_index, rec, name)) in top_level.into_iter().enumerate() {
        if portable_cancelled(cancel) {
            cancelled = true;
            break;
        }
        if let Some(candidate) =
            analyze_portable_candidate(data, prefix_index, rec, name, subtree_skip, cancel)
        {
            candidates.push(candidate);
        } else if portable_cancelled(cancel) {
            cancelled = true;
            break;
        }
        if let Some(cb) = progress {
            let done = index as u64 + 1;
            if done == total || done % 32 == 0 {
                unsafe { cb(2, done, total) };
            }
        }
    }
    (candidates, prefix_status, cancelled)
}

/// Runs the portable-app MFT traversal inside Rust and returns only candidate
/// summaries. The large VolumeData and UTF-16 name pool never cross into C#.
/// `cancel_flag` points to an aligned AtomicI32 owned by the caller.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mft_portable_candidates_ffi(
    volume_root: *const u16,
    prefixes: *const u16,
    excluded_names: *const u16,
    subtree_skip_names: *const u16,
    cancel_flag: *const AtomicI32,
    progress: ProgressFn,
    out_status: *mut i32,
) -> *mut PortableCandidateResultRaw {
    if out_status.is_null() {
        return ptr::null_mut();
    }
    unsafe { *out_status = -1 };
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let Some(root) = read_wide_string(volume_root) else {
            return Err(-1);
        };
        let Some(prefix_text) = read_wide_string(prefixes) else {
            return Err(-1);
        };
        let excluded_text = read_wide_string(excluded_names).unwrap_or_default();
        let subtree_text = read_wide_string(subtree_skip_names).unwrap_or_default();
        let prefix_paths = parse_prefix_paths(&prefix_text);
        let data = load_or_scan_volume_data_at(&root, &prefix_paths, progress, None)?;
        let excluded = parse_name_set(&excluded_text);
        let subtree = parse_name_set(&subtree_text);
        let (mut candidates, prefix_status, cancelled) = build_portable_candidates(
            &data,
            &prefix_paths,
            &excluded,
            &subtree,
            cancel_flag,
            progress,
        );

        let mut strings = Vec::<u16>::new();
        let mut entries = Vec::with_capacity(candidates.len());
        for candidate in &mut candidates {
            let folder: Vec<u16> = candidate.folder_name.encode_utf16().collect();
            let folder_offset = u32::try_from(strings.len()).map_err(|_| -6)?;
            let folder_len = u32::try_from(folder.len()).map_err(|_| -6)?;
            strings.extend_from_slice(&folder);

            let executable: Vec<u16> = candidate.main_exe_relative.encode_utf16().collect();
            let executable_offset = u32::try_from(strings.len()).map_err(|_| -6)?;
            let executable_len = u32::try_from(executable.len()).map_err(|_| -6)?;
            strings.extend_from_slice(&executable);

            candidate.raw.folder_name_offset = folder_offset;
            candidate.raw.folder_name_len = folder_len;
            candidate.raw.main_exe_offset = executable_offset;
            candidate.raw.main_exe_len = executable_len;
            entries.push(candidate.raw);
        }
        Ok((
            entries,
            strings,
            prefix_status,
            if cancelled { -3 } else { 0 },
        ))
    }));

    let (entries, strings, prefix_status, status) = match result {
        Ok(Ok(value)) => value,
        Ok(Err(code)) => {
            unsafe { *out_status = code };
            return ptr::null_mut();
        }
        Err(_) => {
            unsafe { *out_status = -1000 };
            return ptr::null_mut();
        }
    };

    let mut entries = entries.into_boxed_slice();
    let mut strings = strings.into_boxed_slice();
    let mut prefix_status = prefix_status.into_boxed_slice();
    let output = Box::new(PortableCandidateResultRaw {
        entries: entries.as_mut_ptr(),
        entries_len: entries.len(),
        strings: strings.as_mut_ptr(),
        strings_len: strings.len(),
        prefix_status: prefix_status.as_mut_ptr(),
        prefix_count: prefix_status.len(),
        status,
    });
    std::mem::forget(entries);
    std::mem::forget(strings);
    std::mem::forget(prefix_status);
    unsafe { *out_status = status };
    Box::into_raw(output)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn mft_portable_candidates_free_ffi(result: *mut PortableCandidateResultRaw) {
    if result.is_null() {
        return;
    }
    let result = unsafe { Box::from_raw(result) };
    unsafe {
        drop(Box::from_raw(ptr::slice_from_raw_parts_mut(
            result.entries,
            result.entries_len,
        )));
        drop(Box::from_raw(ptr::slice_from_raw_parts_mut(
            result.strings,
            result.strings_len,
        )));
        drop(Box::from_raw(ptr::slice_from_raw_parts_mut(
            result.prefix_status,
            result.prefix_count,
        )));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashSet;

    fn entry(rec: u32, parent: u32) -> Entry {
        Entry {
            rec,
            parent,
            size: 0,
            last_write: 0,
            flags: 0,
            name_off: 0,
            name_len: 0,
            name_rank: 0,
        }
    }

    fn data(entries: Vec<Entry>, record_count: usize) -> VolumeData {
        let (start, rec_to_idx) = rebuild_indices(&entries, record_count).unwrap();
        VolumeData {
            entries,
            pool: Vec::new(),
            start,
            rec_to_idx,
            record_count,
        }
    }

    fn named_entry(
        rec: u32,
        parent: u32,
        name: &str,
        size: u64,
        flags: u16,
        last_write: u64,
        pool: &mut Vec<u16>,
    ) -> Entry {
        let encoded: Vec<u16> = name.encode_utf16().collect();
        let name_off = pool.len() as u32;
        pool.extend_from_slice(&encoded);
        Entry {
            rec,
            parent,
            size,
            last_write,
            flags,
            name_off,
            name_len: encoded.len() as u16,
            name_rank: 0,
        }
    }

    fn named_data(mut entries: Vec<Entry>, pool: Vec<u16>, record_count: usize) -> VolumeData {
        entries.sort_unstable_by(|a, b| a.parent.cmp(&b.parent).then(a.rec.cmp(&b.rec)));
        let (start, rec_to_idx) = rebuild_indices(&entries, record_count).unwrap();
        VolumeData {
            entries,
            pool,
            start,
            rec_to_idx,
            record_count,
        }
    }

    #[test]
    fn portable_summary_matches_mft_scanner_rules_and_skips_protected_trees() {
        let mut pool = Vec::new();
        let entries = vec![
            named_entry(16, 5, "PortableTool", 0, 0x1, 123456, &mut pool),
            named_entry(17, 16, "app.exe", 2 * 1024 * 1024, 0, 1, &mut pool),
            named_entry(18, 16, "lib.dll", 20, 0, 1, &mut pool),
            named_entry(19, 16, "settings.ini", 10, 0, 1, &mut pool),
            named_entry(20, 16, "bin", 0, 0x1, 1, &mut pool),
            named_entry(21, 20, "helper.exe", 4 * 1024 * 1024, 0, 1, &mut pool),
            named_entry(22, 16, "cache", 0, 0x1, 1, &mut pool),
            named_entry(23, 22, "ignored.exe", 10 * 1024 * 1024, 0, 1, &mut pool),
            named_entry(24, 16, "hidden.exe", 5 * 1024 * 1024, 0x4, 1, &mut pool),
            named_entry(25, 5, "node_modules", 0, 0x1, 1, &mut pool),
            named_entry(26, 25, "not-an-app.exe", 20 * 1024 * 1024, 0, 1, &mut pool),
        ];
        let volume = named_data(entries, pool, 32);
        let (found, prefix_status, cancelled) = build_portable_candidates(
            &volume,
            &[Vec::new()],
            &parse_name_set("node_modules;Windows"),
            &parse_name_set("cache;Logs"),
            ptr::null(),
            None,
        );

        assert!(!cancelled);
        assert_eq!(prefix_status, vec![1]);
        assert_eq!(found.len(), 1);
        let candidate = &found[0];
        assert_eq!(candidate.folder_name, "PortableTool");
        assert_eq!(candidate.raw.exe_top_count, 1);
        assert_eq!(candidate.raw.non_installer_exe_count, 2);
        assert_eq!(candidate.raw.dll_count, 1);
        assert_eq!(candidate.raw.file_count, 4);
        assert_eq!(candidate.raw.total_bytes, 6 * 1024 * 1024 + 30);
        assert_eq!(candidate.raw.main_exe_size, 4 * 1024 * 1024);
        assert_eq!(candidate.main_exe_relative, "bin\\helper.exe");
        assert_eq!(candidate.raw.last_write, 123456);
        assert_eq!(candidate.raw.flags & 2, 2); // settings.ini
    }

    #[test]
    fn portable_summary_honors_cancellation_and_reports_prefixes() {
        let mut pool = Vec::new();
        let entries = vec![
            named_entry(16, 5, "PortableTool", 0, 0x1, 1, &mut pool),
            named_entry(17, 16, "app.exe", 2 * 1024 * 1024, 0, 1, &mut pool),
        ];
        let volume = named_data(entries, pool, 24);
        let cancel = AtomicI32::new(1);
        let (found, prefix_status, cancelled) = build_portable_candidates(
            &volume,
            &[Vec::new(), "Missing".encode_utf16().collect()],
            &HashSet::new(),
            &HashSet::new(),
            &cancel,
            None,
        );
        assert!(cancelled);
        assert!(found.is_empty());
        assert_eq!(prefix_status, vec![1, 0]);
    }

    #[test]
    fn portable_ffi_layout_is_fixed_width_on_windows_x64() {
        assert_eq!(std::mem::size_of::<PortableCandidateRaw>(), 64);
        #[cfg(target_pointer_width = "64")]
        assert_eq!(std::mem::size_of::<PortableCandidateResultRaw>(), 56);
    }

    #[test]
    fn folder_sizes_walks_tree_and_skips_reparse_directories() {
        let mut root_file = entry(16, 5);
        root_file.size = 10;
        let mut child_dir = entry(17, 5);
        child_dir.flags = 0x1;
        let mut child_file = entry(18, 17);
        child_file.size = 20;
        let mut reparse_dir = entry(19, 5);
        reparse_dir.flags = 0x1 | 0x2;
        let mut linked_file = entry(20, 19);
        linked_file.size = 1000;

        let mut d = data(
            vec![root_file, child_dir, child_file, reparse_dir, linked_file],
            32,
        );
        d.entries
            .sort_unstable_by(|a, b| a.parent.cmp(&b.parent).then(a.rec.cmp(&b.rec)));
        let (start, rec_to_idx) = rebuild_indices(&d.entries, d.record_count).unwrap();
        d.start = start;
        d.rec_to_idx = rec_to_idx;

        let roots = vec![Vec::<u16>::new()];
        assert_eq!(folder_sizes(&d, &roots), vec![30]);
        assert_eq!(
            folder_sizes(&d, &["missing".encode_utf16().collect()]),
            vec![-1]
        );
    }

    #[test]
    fn ancestors_hit_walks_parent_chain() {
        let d = data(vec![entry(6, 5), entry(7, 6), entry(8, 5)], 16);
        let set: HashSet<u32> = [6u32].into_iter().collect();
        assert!(ancestors_hit_prefix(&d, 7, &set));
        assert!(ancestors_hit_prefix(&d, 6, &set));
        assert!(!ancestors_hit_prefix(&d, 8, &set));
    }

    #[test]
    fn ancestors_miss_outside_tree() {
        let d = data(vec![entry(6, 5), entry(7, 6)], 16);
        let set: HashSet<u32> = [6u32].into_iter().collect();
        assert!(!ancestors_hit_prefix(&d, 5, &set));
        assert!(!ancestors_hit_prefix(&d, 100, &set));
    }

    #[test]
    #[ignore = "consulta o journal USN real do volume C: (execute em sessão elevada com acesso ao volume bruto)"]
    fn journal_delta_reads_real_c() {
        let device = crate::mft::volume_device("C:\\");
        let h = crate::mft::open_handle(&device).unwrap_or_else(|code| {
            panic!("open C: failed rc={code}, win32={}", unsafe {
                crate::mft::GetLastError()
            })
        });
        let st = query_usn_journal(h).expect("journal query");
        let mut query = [0u8; 56];
        let mut query_ret = 0u32;
        unsafe {
            DeviceIoControl(
                h,
                FSCTL_QUERY_USN_JOURNAL,
                ptr::null(),
                0,
                query.as_mut_ptr(),
                query.len() as u32,
                &mut query_ret,
                ptr::null_mut(),
            );
        }
        eprintln!(
            "USN query ret={query_ret} id={:#x} first={:#x} next={:#x} lowest={:#x} max={:#x}",
            le_u64(&query, 0),
            le_u64(&query, 8),
            le_u64(&query, 16),
            le_u64(&query, 24),
            le_u64(&query, 32)
        );
        eprintln!(
            "journal id={:x} first={:x} next={:x}",
            st.id, st.first_usn, st.next_usn
        );
        // Exercita uma janela pequena e recente, evitando exceder o limite
        // de registros do scanner ao percorrer todo o journal historico.
        let start = st.first_usn;
        let delta = read_journal_delta(h, st.id, start, st.next_usn);
        unsafe { CloseHandle(h) };
        let delta = delta.expect("delta read");
        eprintln!("delta records: {}", delta.len());
        assert!(!delta.is_empty() || st.next_usn == start);
    }

    #[test]
    fn usn_reason_mask_contains_only_defined_bits() {
        assert_eq!(USN_REASON_ALL_DEFINED, 0x81FF_FF77);
        assert_ne!(
            USN_REASON_ALL_DEFINED & 0x0100_0000,
            0,
            "bit 24 is DESIRED_STORAGE_CLASS_CHANGE"
        );
        assert_eq!(USN_REASON_ALL_DEFINED & 0x7, 0x7);
        assert_eq!(USN_REASON_ALL_DEFINED & 0x70, 0x70);
        assert_eq!(USN_REASON_ALL_DEFINED & 0x8000_0000, 0x8000_0000);
        assert_eq!(std::mem::size_of::<ReadUsnJournalInput>(), 40);
        assert_eq!(std::mem::offset_of!(ReadUsnJournalInput, journal_id), 32);
    }

    #[test]
    #[ignore = "diagnostico do FSCTL_READ_USN_JOURNAL real no volume C:"]
    fn diagnose_usn_read_parameters_c() {
        let device = crate::mft::volume_device("C:\\");
        let h = crate::mft::open_handle(&device).expect("open C:");
        let st = query_usn_journal(h).expect("journal query");
        let mut query = [0u8; 56];
        let mut query_ret = 0u32;
        unsafe {
            DeviceIoControl(
                h,
                FSCTL_QUERY_USN_JOURNAL,
                ptr::null(),
                0,
                query.as_mut_ptr(),
                query.len() as u32,
                &mut query_ret,
                ptr::null_mut(),
            );
        }
        eprintln!(
            "USN query ret={query_ret} id={:#x} first={:#x} next={:#x} lowest={:#x} max={:#x}",
            le_u64(&query, 0),
            le_u64(&query, 8),
            le_u64(&query, 16),
            le_u64(&query, 24),
            le_u64(&query, 32)
        );
        let starts = [st.first_usn, st.next_usn.saturating_sub(8192), 0];
        let masks = [
            USN_REASON_ALL_DEFINED,
            0xFFFF_FFFF,
            0x7FFF_FFFF,
            0x8000_0000,
            0x0000_FFFF,
        ];
        let mut buffer = vec![0u8; 4096];
        for start in starts {
            for mask in masks {
                let input = ReadUsnJournalInput {
                    start_usn: start as i64,
                    reason_mask: mask,
                    return_only_on_close: 0,
                    timeout: 0,
                    bytes_to_wait_for: 0,
                    journal_id: st.id,
                };
                let mut ret = 0u32;
                let ok = unsafe {
                    DeviceIoControl(
                        h,
                        FSCTL_READ_USN_JOURNAL,
                        (&input as *const ReadUsnJournalInput).cast(),
                        40,
                        buffer.as_mut_ptr(),
                        buffer.len() as u32,
                        &mut ret,
                        ptr::null_mut(),
                    )
                };
                let next = if ret >= 8 { le_u64(&buffer, 0) } else { 0 };
                eprintln!(
                    "USN probe start={start:#x} mask={mask:#010x} ok={ok} ret={ret} next={next:#x} err={}",
                    unsafe { GetLastError() }
                );
            }
        }
        unsafe { CloseHandle(h) };
    }

    fn temp_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "kl-mftidx-{}-{}-{}",
            name,
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap_or_default()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    // "C:" (ScanAllVolumes) e "C:\\" (FolderSizeMft/GetPathRoot) precisam cair no
    // MESMO .klmft — antes geravam C_.klmft e C__.klmft, ~600 MB cada.
    #[test]
    fn both_root_spellings_point_at_one_index_file() {
        let dir = temp_dir("naming");
        let without_sep = index_path_in(&dir, "C:");
        let with_sep = index_path_in(&dir, "C:\\");
        assert_eq!(without_sep, with_sep);
        assert_eq!(
            without_sep.file_name().and_then(|n| n.to_str()),
            Some("C_.klmft")
        );
        let _ = std::fs::remove_dir_all(&dir);
    }

    // Estado deixado pelo bug: o canonico do C: convivendo com o orfao da
    // grafia com barra. A limpeza roda para as duas grafias e no fim so' o
    // canonico fica (e o indice de outra unidade nao e' tocado).
    #[test]
    fn cleanup_keeps_only_the_canonical_index_file() {
        let dir = temp_dir("cleanup");
        for name in ["C_.klmft", "C__.klmft", "D_.klmft"] {
            std::fs::write(dir.join(name), b"x").expect("write fixture");
        }
        let mut left: Vec<String> = Vec::new();
        for root in ["C:", "C:\\"] {
            let canonical = index_path_in(&dir, root);
            cleanup_legacy_index_files_in(&dir, root, &canonical);
            left = std::fs::read_dir(&dir)
                .expect("read_dir")
                .flatten()
                .map(|e| e.file_name().to_string_lossy().into_owned())
                .collect();
            left.sort();
        }
        assert_eq!(left, vec!["C_.klmft".to_string(), "D_.klmft".to_string()]);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn rejects_corrupt_index_header_before_dense_allocation() {
        let dir = temp_dir("bad-header");
        let path = dir.join("C_.klmft");
        let mut header = [0u8; HEADER_SIZE];
        header[0..8].copy_from_slice(&INDEX_MAGIC.to_le_bytes());
        header[8..12].copy_from_slice(&INDEX_VERSION.to_le_bytes());
        header[16..24].copy_from_slice(&u64::MAX.to_le_bytes());
        std::fs::write(&path, header).expect("write corrupt header");

        assert!(load_index(&path).is_none());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn rejects_trailing_bytes_in_persistent_index() {
        let dir = temp_dir("trailing-bytes");
        let path = dir.join("C_.klmft");
        let mut bytes = vec![0u8; HEADER_SIZE + 1];
        bytes[0..8].copy_from_slice(&INDEX_MAGIC.to_le_bytes());
        bytes[8..12].copy_from_slice(&INDEX_VERSION.to_le_bytes());
        bytes[16..24].copy_from_slice(&1u64.to_le_bytes());
        std::fs::write(&path, bytes).expect("write malformed index");

        assert!(load_index(&path).is_none());
        let _ = std::fs::remove_dir_all(&dir);
    }

    // End-to-end real: le o $MFT do C: e grava o indice num diretorio
    // temporario. Duas chamadas com grafias diferentes da raiz precisam
    // deixar UM unico .klmft. Fora do default porque le o volume de verdade
    // (lento e precisa de admin): rode com `cargo test -- --ignored`.
    #[test]
    #[ignore = "le o $MFT real do C: (lento, precisa de admin)"]
    fn real_c_scan_leaves_one_index_file() {
        let dir = temp_dir("real-c");
        let prefixes: Vec<Vec<u16>> = vec!["Windows/System32/config".encode_utf16().collect()];
        for root in ["C:", "C:\\"] {
            scan_volume_indexed_at(root, &prefixes, None, Some(&dir)).expect("scan C:");
        }
        let mut names: Vec<String> = std::fs::read_dir(&dir)
            .expect("read_dir")
            .flatten()
            .map(|e| e.file_name().to_string_lossy().into_owned())
            .filter(|n| n.ends_with(".klmft"))
            .collect();
        names.sort();
        assert_eq!(names, vec!["C_.klmft".to_string()]);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
