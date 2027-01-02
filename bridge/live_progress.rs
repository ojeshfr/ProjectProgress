//! App-owned, read-only checkpoint ledger. Evidence is a label, never opened.
use std::{fs,io::Read,path::Path};
const MAX:u64=64*1024;
#[derive(Debug,Clone,Copy,PartialEq,Eq)]
pub enum CheckState{Planned,Active,Verified}
#[derive(Debug,Clone)]
pub struct Checkpoint{pub id:String,pub milestone:String,pub title:String,pub status:CheckState,pub evidence:String,pub verified_at:String}
#[derive(Debug,Clone)]
pub struct LiveSnapshot{pub updated_at:String,pub checks:Vec<Checkpoint>}
impl LiveSnapshot{
 pub fn verified_count(&self)->usize{self.checks.iter().filter(|c|c.status==CheckState::Verified).count()}
 pub fn planned_count(&self)->usize{self.checks.len()}
}
#[derive(Default)]
pub struct LiveReader{last:Option<Vec<u8>>}
impl LiveReader{
 /// None means unchanged, not an empty ledger. On Err, do not present cached credit as fresh.
 pub fn refresh(&mut self,path:&Path)->Result<Option<LiveSnapshot>,String>{
  let m=metadata(path).inspect_err(|_|self.last=None)?;
  let stamp=m.modified().ok().map(|t|(t,m.len()));
  let prev=self.last.take();
  let mut bytes=Vec::with_capacity(m.len() as usize);
  fs::File::open(path).and_then(|f|f.take(MAX+1).read_to_end(&mut bytes)).map_err(|_|"Could not read checkpoint ledger locally.".to_owned())?;
  if bytes.len() as u64>MAX{return Err("Checkpoint ledger is too large.".into())}
  let after=metadata(path).ok().and_then(|m|m.modified().ok().map(|t|(t,m.len())));
  if let Some(first)=stamp{if after!=Some(first)||bytes.len() as u64!=first.1{return Err("Ledger changed while reading; refresh again.".into())}}
  if stamp.is_some()&&prev.as_deref()==Some(bytes.as_slice()){self.last=prev;return Ok(None)}
  // Validate before caching to avoid cloning; cache invalid stable revisions too, so a timer does not scan them repeatedly.
  let parsed=std::str::from_utf8(&bytes).map_err(|_|"Ledger must be UTF-8.".to_owned()).and_then(parse);
  if stamp.is_some(){self.last=Some(bytes)}
  parsed.map(Some)
 }
}
fn metadata(path:&Path)->Result<fs::Metadata,String>{
 if !path.is_absolute(){return Err("Checkpoint ledger needs an absolute local path.".into())}
 #[cfg(windows)]{
   use std::os::windows::fs::MetadataExt;
   let name=path.to_string_lossy();let b=name.as_bytes();
   if b.get(1)!=Some(&b':')||!b[0].is_ascii_alphabetic(){return Err("Checkpoint ledger must use a local drive.".into())}
   #[link(name="kernel32")] extern "system" {fn GetDriveTypeW(p:*const u16)->u32;}
   let drive=[b[0] as u16,58,92,0];
   if !matches!(unsafe{GetDriveTypeW(drive.as_ptr())},2|3|6){return Err("Checkpoint ledger drive is not local.".into())}
   for part in path.ancestors().skip(1).collect::<Vec<_>>().into_iter().rev(){
    if part.as_os_str().is_empty()||!part.is_absolute(){continue}
    let m=fs::symlink_metadata(part).map_err(|_|"Checkpoint ledger folder unavailable.".to_owned())?;
    if m.file_attributes()&0x400!=0{return Err("Checkpoint ledger cannot use redirected folders.".into())}
   }
 }
 let m=fs::symlink_metadata(path).map_err(|_|"No live checkpoint ledger yet.".to_owned())?;
 if !m.file_type().is_file()||m.len()>MAX{return Err("Checkpoint ledger must be a local regular file under 64 KiB.".into())}
 #[cfg(windows)]{
  use std::os::windows::fs::MetadataExt;
  if m.file_attributes()&0x400!=0{return Err("Checkpoint ledger cannot be a redirected file.".into())}
 }
 Ok(m)
}
fn utc(s:&str)->bool{
 let b=s.as_bytes();
 if b.len()!=20{return false}
 for (i,c) in b.iter().enumerate(){
  if let Some(w)=match i{4|7=>Some(b'-'),10=>Some(b'T'),13|16=>Some(b':'),19=>Some(b'Z'),_=>None}{if *c!=w{return false}}
  else if !c.is_ascii_digit(){return false}
 }
 let n=|i:usize| u16::from(b[i]-b'0')*10+u16::from(b[i+1]-b'0');
 let year=n(0)*100+n(2);
 let leap=year%4==0&&(year%100!=0||year%400==0);
 let max_day=match n(5){1|3|5|7|8|10|12=>31,4|6|9|11=>30,2=>if leap{29}else{28},_=>0};
 (1..=max_day).contains(&n(8))&&n(11)<24&&n(14)<60&&n(17)<60
}
fn windows_reserved(seg:&str)->bool{
 let stem=seg.split('.').next().unwrap_or(seg).trim_end_matches(' ');
 let b=stem.as_bytes();
 b.eq_ignore_ascii_case(b"CON")||b.eq_ignore_ascii_case(b"PRN")||b.eq_ignore_ascii_case(b"AUX")||b.eq_ignore_ascii_case(b"NUL")
  ||(b.len()==4&&(b[..3].eq_ignore_ascii_case(b"COM")||b[..3].eq_ignore_ascii_case(b"LPT"))&&matches!(b[3],b'1'..=b'9'))
}
fn evidence(s:&str)->bool{
 !s.is_empty()&&s.len()<=300 && !s.starts_with('/') && !s.starts_with('\\')
 && !s.contains([':', '\\','?','#'])
 && s.split('/').all(|x| !x.trim().is_empty()&&x!="."&&x!=".."&&!x.ends_with(['.',' '])&&x.bytes().all(|b|b.is_ascii_alphanumeric()||b"._ -".contains(&b))&&!windows_reserved(x))
}
pub fn parse(raw:&str)->Result<LiveSnapshot,String>{
 if raw.len() as u64>MAX{return Err("Checkpoint ledger is too large.".into())}
 let mut lines=raw.trim_start_matches('\u{feff}').lines();
 let header:Vec<_>=lines.next().unwrap_or("").split('\t').collect();
 if header.len()!=3||header[0]!="PROJECTPROGRESS-CHECKS"||header[1]!="1"||!utc(header[2]){return Err("Invalid checkpoint ledger header.".into())}
 let mut checks=vec![];
 let mut ids=std::collections::HashSet::new();
 for l in lines.filter(|x|!x.is_empty()){
  if checks.len()>=256{return Err("Too many checkpoint rows.".into())}
  let f:Vec<_>=l.split('\t').collect();
  if f.len()!=6 || f[0].is_empty()||f[0].len()>80||!f[0].bytes().all(|c|c.is_ascii_alphanumeric()||b"._-".contains(&c))
   || f[1].is_empty()||f[1].len()>40||!f[1].bytes().all(|c|c.is_ascii_alphanumeric()||b"._-".contains(&c))
   || f[2].trim().is_empty()||f[2].len()>160||f[2].chars().any(char::is_control)||!ids.insert(f[0]){
   return Err("Invalid or duplicate checkpoint row.".into());
  }
  let valid=evidence(f[4])&&utc(f[5])&&f[5]<=header[2];
  let status=match f[3]{"planned"=>CheckState::Planned,"active"=>CheckState::Active,
    "verified" if valid=>CheckState::Verified,"verified"=>CheckState::Planned,
    _=>return Err("Unknown checkpoint state.".into())};
  let show=status==CheckState::Verified;
  checks.push(Checkpoint{id:f[0].into(),milestone:f[1].into(),title:f[2].into(),status,evidence:if show{f[4].into()}else{String::new()},verified_at:if show{f[5].into()}else{String::new()}});
 }
 if checks.is_empty(){return Err("Checkpoint ledger has no planned checks.".into())}
 Ok(LiveSnapshot{updated_at:header[2].into(),checks})
}
#[cfg(test)] mod tests{
 use super::*;
 const HEAD:&str="PROJECTPROGRESS-CHECKS\t1\t2026-12-16T11:00:00Z\n";
 #[test] fn count_only_evidenced(){
  let s=parse(&format!("{HEAD}m4.win\tM4\tWindows proof\tverified\t.cache/m4/report.log\t2026-12-16T10:59:01Z\nm4.mob\tM4\tAndroid proof\tverified\t\t\nm4.pair\tM4\tPaired proof\tactive\t\t\n")).unwrap();
  assert_eq!((s.verified_count(),s.planned_count()),(1,3));
  assert_eq!(s.checks[1].status,CheckState::Planned);
 }
 #[test]fn malformed_evidence_is_not_credit(){
  for e in ["../../a","https://example.test/x","C:/private/key","/tmp/a","//net/x",""]{
   let s=parse(&format!("{HEAD}a\tM4\tExample\tverified\t{e}\t2026-12-16T10:59:01Z\n")).unwrap();
   assert_eq!(s.verified_count(),0); assert!(s.checks[0].evidence.is_empty());
  }
 }
 #[test]fn invalid_future_time(){let s=parse(&format!("{HEAD}a\tM4\tExample\tverified\tx.log\t2026-12-16T11:00:01Z\n")).unwrap();assert_eq!(s.verified_count(),0);}
 #[test]fn impossible_calendar_dates_do_not_earn_credit(){
  let header="PROJECTPROGRESS-CHECKS\t1\t2026-12-31T00:00:00Z\n";
  for invalid in ["2026-02-29T10:59:01Z","2026-04-31T10:59:01Z","2026-02-30T10:59:01Z"] {
   let row=format!("{header}a\tM4\tExample\tverified\tx.log\t{invalid}\n");
   assert_eq!(parse(&row).unwrap().verified_count(),0,"{invalid}");
  }
  let bad_header="PROJECTPROGRESS-CHECKS\t1\t2026-02-30T00:00:00Z\na\tM4\tExample\tplanned\t\t\n";
  assert!(parse(bad_header).is_err());
  let leap="PROJECTPROGRESS-CHECKS\t1\t2024-02-29T12:00:00Z\na\tM4\tExample\tverified\tx.log\t2024-02-29T11:59:00Z\n";
  assert_eq!(parse(leap).unwrap().verified_count(),1);
  assert!(utc("2000-02-29T23:59:59Z"));assert!(!utc("1900-02-29T00:00:00Z"));assert!(!utc("2100-02-29T00:00:00Z"));assert!(!utc("2026-11-31T00:00:00Z"));
 }
 #[test]fn duplicate_rejected(){let row="a\tM4\tA\tplanned\t\t\n";assert!(parse(&format!("{HEAD}{row}{row}")).is_err());}
 #[test]fn non_path_reads_rejected(){assert!(LiveReader::default().refresh(Path::new("relative.tsv")).is_err())}
 #[test]fn mtime_refresh(){
  let dir=std::env::current_dir().unwrap().join(format!("live-progress-{}",std::process::id()));
  fs::create_dir_all(&dir).unwrap();
  let path=dir.join("test.tsv");
  fs::write(&path,format!("{HEAD}a\tM4\tFirst\tplanned\t\t\n")).unwrap();
  let mut r=LiveReader::default();
  assert_eq!(r.refresh(&path).unwrap().unwrap().verified_count(),0);
  assert!(r.refresh(&path).unwrap().is_none());
  fs::write(&path,format!("{HEAD}a\tM4\tFirst\tverified\ta.log\t2026-12-16T10:59:01Z\n")).unwrap();
  assert_eq!(r.refresh(&path).unwrap().unwrap().verified_count(),1);
  fs::remove_file(path).unwrap();fs::remove_dir(dir).unwrap();
 }
 #[test]fn windows_unsafe_evidence_is_not_credit(){
  for e in ["report.log.","sub./report.log","...","report.log ","sub /report.log",".. /proof.log"," ",".cache/   /report.log","CON","con","PRN","AUX","NUL","COM1","com9","LPT1","lpt9","NUL.txt","con.log","aux.tar.gz","COM1.bin","LPT9.log","CON .txt","NUL   .log","CON/report.log","sub/NUL/report.log"]{
   let s=parse(&format!("{HEAD}a\tM4\tExample\tverified\t{e}\t2026-12-16T10:59:01Z\n")).unwrap();
   assert_eq!(s.verified_count(),0,"{e:?}"); assert_eq!(s.checks[0].status,CheckState::Planned);assert!(s.checks[0].evidence.is_empty());assert!(s.checks[0].verified_at.is_empty());
  }
 }
 #[test]fn valid_windows_safe_evidence_is_credit(){
  for e in [".cache/sub-folder/report name.log","console.log","config.json","null.log","com10.log","lpt10.log","con_1.log","aux-report.log","my con.log",".con"]{
   let s=parse(&format!("{HEAD}a\tM4\tExample\tverified\t{e}\t2026-12-16T10:59:01Z\n")).unwrap();
   assert_eq!(s.verified_count(),1,"{e:?}");assert_eq!(s.checks[0].evidence,e);
  }
 }
}

#[cfg(all(test,windows))]
#[test]
fn transient_share_lock_retries_same_revision() {
    use std::os::windows::fs::OpenOptionsExt;
    let dir=std::env::current_dir().unwrap().join(format!("lock-test-{}",std::process::id()));
    fs::create_dir_all(&dir).unwrap();
    let path=dir.join("ledger.tsv");
    fs::write(&path,"PROJECTPROGRESS-CHECKS\t1\t2026-12-16T11:00:00Z\na\tM4\tExample\tverified\tx.log\t2026-12-16T10:59:01Z\n").unwrap();
    let lock=fs::OpenOptions::new().read(true).share_mode(0).open(&path).unwrap();
    let mut reader=LiveReader::default();
    assert!(metadata(&path).is_ok(),"metadata should remain readable");
    assert!(reader.refresh(&path).is_err(),"share lock should fail read");
    drop(lock);
    let result=reader.refresh(&path);
    fs::remove_file(&path).unwrap();
    fs::remove_dir(&dir).unwrap();
    assert_eq!(result.unwrap().expect("retry after transient read failure").verified_count(),1);
}
#[cfg(test)]
#[test]
fn stable_invalid_revision_is_cached_but_valid_update_is_read() {
    let dir=std::env::current_dir().unwrap().join(format!("stable-invalid-test-{}",std::process::id()));
    fs::create_dir_all(&dir).unwrap();
    let path=dir.join("ledger.tsv");
    let mut reader=LiveReader::default();
    fs::write(&path,"bad-header\n").unwrap();
    assert!(reader.refresh(&path).is_err());
    assert!(reader.refresh(&path).unwrap().is_none());
    fs::write(&path,[255,254,0]).unwrap();
    assert!(reader.refresh(&path).is_err());
    assert!(reader.refresh(&path).unwrap().is_none());
    fs::write(&path,"PROJECTPROGRESS-CHECKS\t1\t2026-12-16T11:00:00Z\na\tM4\tExample\tverified\tx.log\t2026-12-16T10:59:01Z\n").unwrap();
    assert_eq!(reader.refresh(&path).unwrap().unwrap().verified_count(),1);
    assert!(reader.refresh(&path).unwrap().is_none());
    fs::remove_file(&path).unwrap();
    fs::remove_dir(&dir).unwrap();
}

#[cfg(test)] mod same_stamp_tests {
 use super::*;
 #[test]fn changed_content_with_same_length_and_mtime_is_not_unchanged(){
  let dir=std::env::current_dir().unwrap().join(format!("same-stamp-{}",std::process::id()));
  fs::create_dir_all(&dir).unwrap();let path=dir.join("test.tsv");
  let a="PROJECTPROGRESS-CHECKS\t1\t2027-01-02T06:00:00Z\na\tM1\tProof A\tplanned\t\t\n";
  let b="PROJECTPROGRESS-CHECKS\t1\t2027-01-02T06:00:00Z\na\tM1\tProof B\tplanned\t\t\n";
  assert_eq!(a.len(),b.len());
  fs::write(&path,a).unwrap(); let stamp=fs::metadata(&path).unwrap().modified().unwrap();
  let mut reader=LiveReader::default();
  assert_eq!(reader.refresh(&path).unwrap().unwrap().checks[0].title,"Proof A");
  fs::write(&path,b).unwrap();fs::File::options().write(true).open(&path).unwrap().set_modified(stamp).unwrap();
  assert_eq!(fs::metadata(&path).unwrap().modified().unwrap(),stamp);
  let changed=reader.refresh(&path);let unchanged=reader.refresh(&path);
  fs::remove_file(&path).unwrap();fs::remove_dir(&dir).unwrap();
  assert_eq!(changed.unwrap().unwrap().checks[0].title,"Proof B");assert!(unchanged.unwrap().is_none());
 }
}
