//! The state file over Rabdi's recorded blocks: a store built from one goes on exactly as the store it came from, any
//! other file is refused, and a failed or stopped import leaves nothing that opens.

use super::{Control, Import, export, import};
use crate::tests::{RABDI_GENESIS, every_entity, rabdi_blocks};
use crate::*;
use arkiv_golemdb_state::accounts::{CELL_BALANCE, CELL_NONCE};
use golemdb_branch::read_head_state;
use golemdb_cells::{CellChange, CellKey, CellKind, CellNameRef, CellValue, Cells, reserved, system, tables as cell_tables};
use golemdb_index::{Index, IndexTerm, PostingChange, tables as index_tables};
use golemdb_merkle::{HashProvider as _, Keccak256Hasher, RootRef};
use golemdb_storage::{MemoryStore, ReadCursor, ReadTransaction, Store as _, Table, WriteTransaction};
use golemdb_storage_mdbx::MdbxStore;
use std::collections::BTreeMap;
use std::fs::Permissions;
use std::os::unix::fs::{FileExt as _, PermissionsExt as _};
use std::path::PathBuf;
use std::sync::atomic::AtomicI64;

type Rows = Vec<(Vec<u8>, Vec<u8>)>;

/// A directory of its own that goes with the test.
struct Scratch(PathBuf);

impl Scratch {
    fn new() -> Self {
        static NEXT: AtomicU64 = AtomicU64::new(0);
        let dir = std::env::temp_dir().join(format!("arkiv-ffi-state-{}-{}", std::process::id(), NEXT.fetch_add(1, Ordering::Relaxed)));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir(&dir).unwrap();
        Self(dir)
    }

    fn file(&self, name: &str, bytes: &[u8]) -> PathBuf {
        let path = self.0.join(name);
        std::fs::write(&path, bytes).unwrap();
        path
    }
}

impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn open(dir: &Path) -> eyre::Result<Node> {
    Node::open(RABDI_GENESIS, Some(dir))
}

/// The state file of the store in `dir`, which must be closed, and the root the export names.
fn exported(dir: &Path, scratch: &Scratch) -> (Vec<u8>, B256) {
    let path = scratch.0.join("exported");
    let out = export(dir, &path, Control::default()).unwrap();
    let bytes = std::fs::read(&path).unwrap();
    std::fs::remove_file(&path).unwrap();
    assert_eq!(out[40..], [(rows_of(&bytes).len() as u64).to_le_bytes(), (bytes.len() as u64).to_le_bytes()].concat());
    (bytes, B256::from_slice(&out[8..40]))
}

fn rows_of(mut file: &[u8]) -> Rows {
    fn take<'a>(file: &mut &'a [u8], len: usize) -> &'a [u8] {
        let (taken, rest) = file.split_at(len);
        *file = rest;
        taken
    }
    assert_eq!(take(&mut file, 5), b"ARKS\x01");
    let mut rows = Vec::new();
    while !file.is_empty() {
        let key_len = u16::from_be_bytes(take(&mut file, 2).try_into().unwrap());
        let key = take(&mut file, key_len.into()).to_vec();
        let value_len = u32::from_be_bytes(take(&mut file, 4).try_into().unwrap());
        rows.push((key, take(&mut file, value_len as usize).to_vec()));
    }
    rows
}

fn file_of<'a>(rows: impl IntoIterator<Item = (&'a Vec<u8>, &'a Vec<u8>)>) -> Vec<u8> {
    let mut file = b"ARKS\x01".to_vec();
    for (key, value) in rows {
        file.extend_from_slice(&(key.len() as u16).to_be_bytes());
        file.extend_from_slice(key);
        file.extend_from_slice(&(value.len() as u32).to_be_bytes());
        file.extend_from_slice(value);
    }
    file
}

/// The accounts an import lists after its commit.
fn accounts_of(output: &[u8]) -> BTreeMap<Address, (U256, u64)> {
    assert_eq!((output.len() - 8) % 60, 0);
    let account = |row: &[u8]| (Address::from_slice(&row[..20]), (U256::from_be_slice(&row[20..52]), u64::from_le_bytes(row[52..].try_into().unwrap())));
    output[8..].chunks_exact(60).map(account).collect()
}

/// The state after Rabdi's first 450 blocks, with its root and the block that left it.
static RECORDED: LazyLock<(Vec<u8>, B256, B256)> = LazyLock::new(|| {
    let scratch = Scratch::new();
    let dir = scratch.0.join("store");
    let node = open(&dir).unwrap();
    for (block, senders) in rabdi_blocks().into_iter().take(450) {
        node.execute_block(block, senders, Apply::Commit).unwrap();
    }
    let (_, _, root, tag) = node.head_and_tag().unwrap();
    drop(node);
    let (file, exported_root) = exported(&dir, &scratch);
    assert_eq!(exported_root, root);
    (file, root, tag)
});

/// The new store's head, tag, accounts and entities are the old one's, its own file is the same bytes, and it goes on as
/// the old one does: 50 more blocks reach their roots on both, so the allocator, the earlier roots, the index and the
/// metering records came over too.
#[test]
fn a_store_built_from_a_state_file_goes_on_as_the_one_it_came_from() {
    let blocks = rabdi_blocks();
    let (before, after) = blocks.split_at(650);
    let scratch = Scratch::new();
    let (old_dir, new_dir) = (scratch.0.join("old"), scratch.0.join("new"));
    let old = open(&old_dir).unwrap();
    let mut written = BTreeMap::new();
    for (block, senders) in before {
        let result = old.execute_block(block.clone(), senders.clone(), Apply::Commit).unwrap();
        written.extend(result.accounts.iter().map(|account| (account.address, (account.balance, account.nonce))));
    }
    let head = old.head_and_tag().unwrap();
    drop(old);

    let (state, root) = exported(&old_dir, &scratch);
    assert_eq!(root, head.2);
    let output = import(RABDI_GENESIS, &scratch.file("state", &state), &new_dir, head.3, root, Control::default()).unwrap();
    assert!(exported(&new_dir, &scratch).0 == state, "the new store writes the same file");

    let (old, new) = (open(&old_dir).unwrap(), open(&new_dir).unwrap());
    assert_eq!(new.head_and_tag().unwrap(), head);
    assert_eq!(output[..8], head.0.to_le_bytes());
    let accounts = accounts_of(&output);
    for (address, account) in &accounts {
        assert_eq!(old.account(head.0, *address).unwrap(), Some(*account), "{address}");
        assert_eq!(new.account(head.0, *address).unwrap(), Some(*account), "{address}");
    }
    for (address, account) in &written {
        assert_eq!(accounts.get(address), Some(account), "{address}, which a block wrote, is listed");
    }
    let genesis: serde_json::Value = serde_json::from_str(RABDI_GENESIS).unwrap();
    let funded = genesis["alloc"].as_object().unwrap().iter().filter(|(_, account)| account["balance"] != "0x0");
    assert!(funded.map(|(address, _)| address.parse().unwrap()).all(|address: Address| accounts.contains_key(&address)));

    let answers = |node: &Node| {
        let (commit, ..) = node.head().unwrap();
        let number = commit - 1;
        [("arkiv_query", every_entity()), ("arkiv_getEntityCount", serde_json::json!([]))].map(|(method, params)| {
            let answer = node.rpc(commit, method, &params, number).unwrap();
            assert!(answer.get("result").is_some(), "{method}: {answer}");
            answer
        })
    };
    assert_eq!(answers(&new), answers(&old));
    for (block, senders) in after {
        let expected = old.execute_block(block.clone(), senders.clone(), Apply::Commit).unwrap();
        let result = new.execute_block(block.clone(), senders.clone(), Apply::Commit).unwrap();
        assert_eq!(result.encode(), expected.encode(), "block {}", block.header.number);
    }
    assert_eq!(answers(&new), answers(&old));
    assert_eq!(new.head_and_tag().unwrap(), old.head_and_tag().unwrap());
    drop((old, new));
    assert!(exported(&new_dir, &scratch) == exported(&old_dir, &scratch));
}

#[test]
fn a_file_that_is_not_the_state_is_refused() {
    let (state, root, block) = &*RECORDED;
    let rows = rows_of(state);
    let user = rows.iter().position(|(key, _)| key[..8] >= system::FIRST_USER_RECORD_ID.to_be_bytes()[..]).unwrap();
    let changed = |change: &dyn Fn(&mut Rows)| {
        let mut rows = rows.clone();
        change(&mut rows);
        file_of(rows.iter().map(|(key, value)| (key, value)))
    };
    let patched = |at: usize, bytes: &[u8]| {
        let mut file = state.clone();
        file[at..at + bytes.len()].copy_from_slice(bytes);
        file
    };
    let first_value = 5 + 2 + rows[0].0.len();
    let long = |rows: &mut Rows, record: u64| {
        let row = rows.iter_mut().find(|(key, _)| key[..8] == record.to_be_bytes()).unwrap();
        row.1 = CellValue::from_bytes(&[7; 128]).encoded_bytes().to_vec();
    };
    // Earlier roots whose hashes all fall into the first of the three parts their number asks for.
    let crowded = |rows: &mut Rows| {
        let names = (1_000u64..).map(|commit| CellKey::new(system::ROOTS.id, CellNameRef::raw(&commit.to_be_bytes())).encode());
        let first_part = names.filter(|key| Keccak256Hasher.hash(key)[0] < 0x55).take(21_000);
        rows.extend(first_part.map(|key| (key, CellValue::from_bytes(&[7; 64]).encoded_bytes().to_vec())));
        rows.sort();
    };
    let another_root = "its root is";
    let scratch = Scratch::new();
    let new = scratch.0.join("new");
    drop(open(&new).unwrap());
    let (genesis, genesis_root) = exported(&new, &scratch);
    let cases: [(&str, Vec<u8>, B256, &str); 18] = [
        ("the state of genesis", genesis, genesis_root, "genesis"),
        ("one flipped byte in a value", changed(&|rows| *rows[user].1.last_mut().unwrap() ^= 1), *root, another_root),
        ("one missing row", changed(&|rows| drop(rows.remove(user))), *root, another_root),
        ("one extra row", changed(&|rows| rows.push(([&u64::MAX.to_be_bytes()[..], b"x"].concat(), rows[user].1.clone()))), *root, another_root),
        ("no last row", changed(&|rows| drop(rows.pop())), *root, another_root),
        ("another state root", state.clone(), B256::repeat_byte(7), another_root),
        ("two rows swapped", changed(&|rows| rows.swap(user, user + 1)), *root, "key order"),
        ("a row twice", changed(&|rows| rows.insert(user, rows[user].clone())), *root, "key order"),
        ("a truncated file", state[..state.len() - 1].to_vec(), *root, "ends inside a row"),
        ("a byte after the last row", [&state[..], &[0]].concat(), *root, "ends inside a row"),
        ("nothing", Vec::new(), *root, "ends inside a row"),
        ("a wrong magic", patched(0, b"arks"), *root, "version 1"),
        ("another version", patched(4, &[2]), *root, "version 1"),
        ("a long row among the records' keys", changed(&|rows| long(rows, system::RECORD_KEYS.id)), *root, "is over 128 bytes"),
        ("a long row among the earlier roots", changed(&|rows| long(rows, system::ROOTS.id)), *root, "is over 128 bytes"),
        ("too many rows in one part", changed(&crowded), *root, "not spread"),
        ("a key over the limit", patched(5, &u16::MAX.to_be_bytes()), *root, "over the limit"),
        ("a value over the limit", patched(first_value, &(128 * 1024 + 2u32).to_be_bytes()), *root, "over the limit"),
    ];
    for (what, file, root, reason) in cases {
        let dir = scratch.0.join("store");
        let (status, message) = import(RABDI_GENESIS, &scratch.file("state", &file), &dir, *block, root, Control::default()).unwrap_err();
        assert_eq!(status, Status::BadInput, "{what}: {message}");
        assert!(message.contains(reason), "{what}: {message}");
        assert!(open(&dir).is_err(), "{what}: the directory opens as a store");
        std::fs::remove_dir_all(&dir).unwrap();
    }

    let path = scratch.file("state", state);
    let mut other: serde_json::Value = serde_json::from_str(RABDI_GENESIS).unwrap();
    other["alloc"].as_object_mut().unwrap().values_mut().next().unwrap()["balance"] = "0x7".into();
    let (status, message) = import(&other.to_string(), &path, &scratch.0.join("other"), *block, *root, Control::default()).unwrap_err();
    assert!(status == Status::BadInput && message.contains("another chain"), "a chain with another genesis: {message}");
    assert!(Node::open(&other.to_string(), Some(&scratch.0.join("other"))).is_err());

    // What says nothing about the file is not its fault.
    let occupied = |name: &str| import(RABDI_GENESIS, &path, &scratch.0.join(name), *block, *root, Control::default());
    assert_eq!(occupied("").unwrap_err().0, Status::Internal, "a directory that holds something");
    assert_eq!(import(RABDI_GENESIS, &scratch.0.join("missing"), &scratch.0.join("store"), *block, *root, Control::default()).unwrap_err().0, Status::Internal);
    assert_eq!(export(&scratch.0, &scratch.0.join("out"), Control::default()).unwrap_err().0, Status::Internal, "a directory without a store");
    let blake3 = RABDI_GENESIS.replace("\"keccak-256\"", "\"blake3\"");
    let (status, message) = import(&blake3, &path, &scratch.0.join("store"), *block, *root, Control::default()).unwrap_err();
    assert!(status == Status::Internal && message.contains("hash function"), "a chain with another hash function: {message}");
    assert!(!scratch.0.join("store").exists());
    occupied("store").unwrap();
    assert_eq!(export(&scratch.0.join("store"), &path, Control::default()).unwrap_err().0, Status::Internal, "a file that exists");
}

/// Files can be made in such a directory, so the import would take the store in it for its own. Root lists it all the
/// same, and finds that it is not empty.
#[test]
fn a_store_in_a_directory_that_cannot_be_listed_stays() {
    let (state, root, block) = &*RECORDED;
    let scratch = Scratch::new();
    let dir = scratch.0.join("store");
    let head = open(&dir).unwrap().head().unwrap();
    std::fs::set_permissions(&dir, Permissions::from_mode(0o300)).unwrap();
    let result = import(RABDI_GENESIS, &scratch.file("state", state), &dir, *block, *root, Control::default());
    std::fs::set_permissions(&dir, Permissions::from_mode(0o700)).unwrap();
    assert_eq!(result.unwrap_err().0, Status::Internal);
    assert_eq!(open(&dir).unwrap().head().unwrap(), head);
}

/// A state larger than one transaction and one reading of the file take, at a commit far past genesis: the recorded
/// one with many more earlier roots, accounts and attributes.
struct Large {
    file: Vec<u8>,
    commit: u64,
    accounts: usize,
    root: B256,
    index_root: B256,
    /// Every row the cells imply, by table, as one batch over an empty store writes them.
    derived: [Rows; 5],
}

const DERIVED: [Table; 5] =
    [cell_tables::CELL_TRIE.table(), index_tables::INDEX, index_tables::INDEX_TRIE.table(), index_tables::BITMAP_TRIE.table(), index_tables::BITMAP_CONTAINER.table()];

fn table(tx: &impl ReadTransaction, table: Table) -> Rows {
    let mut cursor = tx.cursor(table, b"").unwrap();
    std::iter::from_fn(|| cursor.next().unwrap()).collect()
}

static LARGE: LazyLock<Large> = LazyLock::new(|| {
    let mut cells: BTreeMap<Vec<u8>, Vec<u8>> = rows_of(&RECORDED.0).into_iter().collect();
    // A record without GolemDB's own note on it does not read.
    let meta = cells.iter().find(|(key, _)| key.ends_with(reserved::META.as_bytes())).unwrap().1.clone();
    let meta = CellValue::parse(meta).unwrap();
    let mut put = |record: u64, name: CellNameRef<'_>, value: CellValue| cells.insert(CellKey::new(record, name).encode(), value.encoded_bytes().to_vec());
    // Past the first span of the commit tags' files.
    let commits = 600_000..640_000u64;
    for commit in commits.clone() {
        put(system::ROOTS.id, CellNameRef::raw(&commit.to_be_bytes()), CellValue::from_bytes(&[commit as u8; 64]));
    }
    // Spread, so that a term's records fill several bitmaps.
    let id = |at: u64| (1 << 20) + 16 * at;
    for at in 0..20_000u64 {
        let mut key = [0; 32];
        key[12..20].copy_from_slice(&at.to_be_bytes());
        let attribute = |value: CellValue| value.with_kind(CellKind::Attribute).unwrap();
        put(system::RECORD_KEYS.id, CellNameRef::raw(&key), CellValue::from_u64(id(at)));
        put(id(at), reserved::KEY, CellValue::from_bytes32(key));
        put(id(at), reserved::META, meta.clone());
        put(id(at), CellNameRef::raw(CELL_BALANCE.as_bytes()), CellValue::from_u256_be(U256::from(at).to_be_bytes()));
        put(id(at), CellNameRef::raw(CELL_NONCE.as_bytes()), CellValue::from_u64(at));
        put(id(at), CellNameRef::raw(b"all"), attribute(CellValue::from_str("same")));
        put(id(at), CellNameRef::raw(b"few"), attribute(CellValue::from_u64(at % 100)));
        put(id(at), CellNameRef::raw(b"one"), attribute(CellValue::from_u64(at)));
    }
    // Zeros as before an address, and no address after them.
    put(system::RECORD_KEYS.id, CellNameRef::raw(&[0; 13]), CellValue::from_u64(id(1)));
    put(system::ALLOC.id, reserved::NEXT_RECORD_ID, CellValue::from_u64(id(20_000)));

    let commit = commits.end;
    let changes: Vec<_> = cells.iter().map(|(key, value)| (CellKey::decode(key).unwrap(), CellValue::parse(value.clone()).unwrap())).collect();
    let postings: Vec<_> = (changes.iter())
        .filter(|(_, value)| value.is_indexable())
        .map(|(key, value)| PostingChange::Add { term: IndexTerm::from_cell_name(key.name(), value.as_view()).unwrap(), record_id: key.record_id() })
        .collect();
    let store = MemoryStore::new();
    let mut tx = store.begin_write().unwrap();
    let state = Cells::new(&Keccak256Hasher).apply(&mut tx, commit, RootRef::Empty, changes.into_iter().map(|(key, value)| CellChange::Put { key, value })).unwrap();
    let index = Index::new(&Keccak256Hasher).apply(&mut tx, commit, RootRef::Empty, postings).unwrap();
    tx.commit().unwrap();
    let tx = store.begin_read().unwrap();
    Large {
        file: file_of(&cells),
        commit,
        accounts: 20_000,
        root: state.root.hash(&Keccak256Hasher).into(),
        index_root: index.root.hash(&Keccak256Hasher).into(),
        derived: DERIVED.map(|name| table(&tx, name)),
    }
});

const LARGE_BLOCK: B256 = B256::repeat_byte(9);

/// Imports the large state from `file` into `dir`, and calls `then` with the value that stops it once `rows` rows are done.
/// Returns what the import came to, and the rows it did.
fn import_large(file: &Path, dir: &Path, rows: i64, then: impl FnOnce(&AtomicI64)) -> (Result<Vec<u8>, (Status, String)>, i64) {
    let control = [AtomicI64::new(0), AtomicI64::new(0)];
    std::thread::scope(|scope| {
        let import = scope.spawn(|| import(RABDI_GENESIS, file, dir, LARGE_BLOCK, LARGE.root, Control::new(&control)));
        while control[1].load(Ordering::Relaxed) < rows && !import.is_finished() {
            std::thread::yield_now();
        }
        then(&control[0]);
        (import.join().unwrap(), control[1].load(Ordering::Relaxed))
    })
}

/// Where the row of the cell `record`, `name` goes on after its key in the large state's file.
fn after_key(record: u64, name: &[u8]) -> usize {
    let key = CellKey::new(record, CellNameRef::raw(name)).encode();
    LARGE.file.windows(key.len()).position(|bytes| bytes == key).unwrap() + key.len()
}

fn overwrite(path: &Path, at: usize, bytes: &[u8]) {
    std::fs::File::options().write(true).open(path).unwrap().write_all_at(bytes, at as u64).unwrap();
}

/// However many transactions and readings the state takes, the store holds exactly the rows that one batch of all its
/// cells gives. The file may change once its cells are read: what follows from them is not read from it again.
#[test]
fn a_large_state_is_built_as_in_one_batch() {
    let scratch = Scratch::new();
    let dir = scratch.0.join("store");
    let path = scratch.file("state", &LARGE.file);
    // An attribute of the first record added. After three times the rows its cell is put, and many after it are not.
    let value = after_key(1 << 20, b"one") + 4;
    let rows = 3 * rows_of(&LARGE.file).len() as i64;
    let (output, done) = import_large(&path, &dir, rows, |_| overwrite(&path, value, CellValue::from_u64(7).with_kind(CellKind::Attribute).unwrap().encoded_bytes()));
    let output = output.unwrap();
    assert!(done > rows, "the file changed meanwhile");
    assert!(accounts_of(&output).len() > LARGE.accounts);
    assert_eq!(open(&dir).unwrap().head_and_tag().unwrap(), (LARGE.commit, LARGE_BLOCK, LARGE.root, LARGE_BLOCK));

    let store = MdbxStore::open(&dir).unwrap();
    let tx = store.begin_read().unwrap();
    let head = read_head_state(&tx).unwrap();
    assert_eq!((B256::from(head.state_root), B256::from(head.index_root)), (LARGE.root, LARGE.index_root));
    for (name, expected) in DERIVED.into_iter().zip(&LARGE.derived) {
        assert!(!expected.is_empty(), "{name:?} is covered");
        assert!(table(&tx, name) == *expected, "{name:?}");
    }
    assert!(table(&tx, Table("Stale")).is_empty());
}

/// The commit comes from the first reading of the file and the cells from later ones. When they do not belong together,
/// the root is right all the same.
#[test]
fn a_file_that_first_names_another_commit_is_refused() {
    let scratch = Scratch::new();
    let (dir, path) = (scratch.0.join("store"), scratch.file("state", &LARGE.file));
    let last = LARGE.commit - 1;
    let name = after_key(system::ROOTS.id, &last.to_be_bytes()) - 8;
    overwrite(&path, name, &(last + 1).to_be_bytes());
    let (result, _) = import_large(&path, &dir, rows_of(&LARGE.file).len() as i64, |_| overwrite(&path, name, &last.to_be_bytes()));
    assert_eq!(result.unwrap_err().0, Status::BadInput);
    assert!(open(&dir).is_err());
}

/// The number of attributes comes from the file and the attributes from the store. A file that changed after its first
/// reading can bring the number to zero.
#[test]
fn the_index_is_complete_whatever_the_number_of_attributes() {
    let scratch = Scratch::new();
    let file = std::fs::File::open(scratch.file("state", &LARGE.file)).unwrap();
    let import = Import { store: MdbxStore::open(scratch.0.join("store")).unwrap(), file: &file, max_value: usize::MAX, control: Control::default() };
    import.put_cells(&import.survey().unwrap()).unwrap();
    assert_eq!(B256::from(import.put_index(LARGE.commit, 0).unwrap().hash(&Keccak256Hasher)), LARGE.index_root);
}

/// Stopped at any point of its work, down to the last rows, the import says so, and what it leaves does not open.
#[test]
fn a_stopped_import_leaves_nothing_that_opens() {
    let scratch = &Scratch::new();
    let state = &scratch.file("state", &LARGE.file);
    let complete = scratch.0.join("complete");
    let (result, all) = import_large(state, &complete, i64::MAX, |_| ());
    result.unwrap();
    let accounts = LARGE.accounts as i64;
    let (early, late) = ([0, all / 5, all * 2 / 5, all * 3 / 5, all * 4 / 5], [all - accounts * 3 / 2, all - accounts / 2, all - 1, all]);
    std::thread::scope(|scope| {
        for (at, stop_at) in early.into_iter().chain(late).enumerate() {
            scope.spawn(move || {
                let dir = scratch.0.join(format!("stopped-{at}"));
                let (result, reached) = import_large(state, &dir, stop_at, |stop| stop.store(1, Ordering::Relaxed));
                let Err((status, message)) = result else {
                    // A late stop can come after the import's last look at it.
                    return assert!(late.contains(&stop_at), "not stopped after {stop_at} of {all} rows");
                };
                assert_eq!(status, Status::Cancelled, "stopped after {stop_at} of {all} rows: {message}");
                assert!((stop_at..=all).contains(&reached), "stopped after {stop_at} of {all} rows, at {reached}");
                assert!(open(&dir).is_err(), "stopped after {stop_at} of {all} rows, the directory opens as a store");
                let file = dir.join("state");
                assert_eq!(export(&dir, &file, Control::default()).unwrap_err().0, Status::Internal);
                assert!(!file.exists(), "stopped after {stop_at} of {all} rows, the directory exports a state");
            });
        }
    });

    let control = [AtomicI64::new(1), AtomicI64::new(0)];
    assert_eq!(export(&complete, &scratch.0.join("out"), Control::new(&control)).unwrap_err().0, Status::Cancelled);
}
