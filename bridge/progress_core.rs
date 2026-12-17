use std::{io::Read,path::Path};
#[derive(Clone,Debug)] pub struct Snapshot{pub title:String,pub source:String,pub milestones:Vec<Milestone>}
#[derive(Clone,Debug)] pub struct Milestone{pub id:String,pub title:String,pub status:String,pub evidence:String,pub verified:bool}
impl Snapshot { pub fn completed(&self)->usize {self.milestones.iter().filter(|x|x.verified).count()} }
fn allowed(p:&Path)->bool{
 let Ok(m)=std::fs::symlink_metadata(p)else{return false};
 #[cfg(windows)]{
  use std::os::windows::fs::MetadataExt;
  if m.file_attributes()&0x400!=0{return false}
 }
 !m.file_type().is_symlink()
}
fn doc(root:&Path,p:&str)->Option<String>{
 let joined=root.join(p); if !allowed(&joined)||!joined.parent().is_some_and(allowed){return None}
 let p=root.join(p).canonicalize().ok()?;
 if !p.starts_with(root)||!p.is_file(){return None}
 let mut bytes=vec![];
 std::fs::File::open(p).ok()?.take(65536).read_to_end(&mut bytes).ok()?;
 Some(String::from_utf8_lossy(&bytes).into_owned())
}
fn new(id:&str,title:&str,status:&str,evidence:&str,verified:bool)->Milestone{
 Milestone{id:id.into(),title:title.chars().take(240).collect(),status:status.chars().take(100).collect(),evidence:evidence.chars().take(500).collect(),verified}
}
pub fn read_project(root:&Path)->Result<Snapshot,String>{
 if !root.is_absolute(){return Err("Choose an absolute local project folder.".into())}
 #[cfg(windows)] {
  let s=root.to_string_lossy();
  if s.as_bytes().get(1)!=Some(&b':'){return Err("Only local drive folders are supported.".into())}
  #[link(name="kernel32")] extern "system" { fn GetDriveTypeW(path:*const u16)->u32; }
  let drive=[s.as_bytes()[0] as u16,58u16,92u16,0u16];
  if unsafe{GetDriveTypeW(drive.as_ptr())}==4{return Err("Network drives are not supported.".into())}
 }
 if root.ancestors().filter(|p|p.is_absolute()).any(|p|!allowed(p)){return Err("Project folder is unavailable or redirected.".into())}
 let root=root.canonicalize().map_err(|_|"Project folder not found or not accessible.".to_owned())?;
 if !root.is_dir(){return Err("Choose a directory, not a file.".into())}
 let title=root.file_name().map(|x|x.to_string_lossy().into_owned()).unwrap_or_else(||"Project".into());
 let mut out=Snapshot{title,source:"No structured evidence. Add a status table or checklist to docs/PROGRESS.md.".into(),milestones:vec![]};
 for p in ["docs/PROGRESS.md","PROGRESS.md","docs/ROADMAP.md","ROADMAP.md"]{
  if let Some(raw)=doc(&root,p){
   let rows=parse(&raw);
   if !rows.is_empty(){out.source=format!("Recorded in {p}. Completion is by recorded item count, not effort.");out.milestones=rows;break}
  }
 }
 Ok(out)
}
fn parse(raw:&str)->Vec<Milestone>{
 const STATES:&[&str]=&["verified locally","verified","implemented","tested","complete","completed","done","in progress","blocked","not started","deferred","pending","open","todo","planned"];
 let mut out=vec![];
 for l in raw.lines(){
 let l=l.trim();
 if let Some(v)=l.strip_prefix("- [x]").or_else(||l.strip_prefix("- [X]")){if !v.trim().is_empty(){out.push(new("",v.trim(),"Done","",true));}}
 else if let Some(v)=l.strip_prefix("- [ ]"){if !v.trim().is_empty(){out.push(new("",v.trim(),"Open","",false));}}
 else if l.starts_with('|'){
 let f:Vec<_>=l.trim_matches('|').split('|').map(|s|s.trim().trim_matches('*')).collect();
 if f.len()>=2&&!f[0].is_empty(){
 let status=f[1].to_ascii_lowercase();
 let recognized=STATES.contains(&status.as_str()) || status.starts_with("verified locally") || status.starts_with("implemented,");
 if recognized{
 let yes=["done","complete","completed","verified","verified locally"].contains(&status.as_str())
 || status.starts_with("verified locally") || status.starts_with("implemented, verified locally")||status.starts_with("implemented, tested, verified locally");
 let (id,name)=f[0].split_once(' ').filter(|(prefix,_)|prefix.starts_with('M')&&prefix.as_bytes().get(1).is_some_and(u8::is_ascii_digit)).unwrap_or(("",f[0]));
 out.push(new(id,name,f[1],f.get(2).copied().unwrap_or(""),yes));
 }}
 }
 if out.len()>=150{break}
 }
 out
}
#[cfg(test)]mod tests{
 use super::*;
 #[test]fn tiny_and_large_have_same_count(){
  let dir=std::env::current_dir().unwrap().join(format!("release-fixture-{}",std::process::id()));
  let tiny=dir.join("tiny");let large=dir.join("large");let unknown=dir.join("unknown");
  for p in [&tiny,&large,&unknown]{std::fs::create_dir_all(p.join("docs")).unwrap();}
  for p in [&tiny,&large]{std::fs::write(p.join("docs/PROGRESS.md"),"- [x] Example A\n- [ ] Example B\n").unwrap();}
  for i in 0..2000{std::fs::write(large.join(format!("unrelated-{i}.txt")),"ignore").unwrap();}
  std::fs::File::create(large.join("unrelated-128MiB.bin")).unwrap().set_len(128*1024*1024).unwrap();
  for p in [&tiny,&large]{let x=read_project(p).unwrap();assert_eq!((x.completed(),x.milestones.len()),(1,2));}
  let x=read_project(&unknown).unwrap();assert!(x.milestones.is_empty());assert!(x.source.contains("No structured evidence"));
  assert!(read_project(Path::new(r"\\example.test\share")).is_err());
  assert!(read_project(Path::new("relative")).is_err());
  std::fs::remove_dir_all(dir).unwrap();
 }
 #[test]fn evidence_cap(){
  let dir=std::env::current_dir().unwrap().join(format!("release-cap-{}",std::process::id()));
  std::fs::create_dir_all(&dir).unwrap();let p=dir.join("PROGRESS.md");
  let raw="x".repeat(65537)+"\n- [x] Beyond limit\n";std::fs::write(&p,raw).unwrap();
  assert!(read_project(&dir).unwrap().milestones.is_empty());
  std::fs::remove_file(p).unwrap();std::fs::remove_dir(dir).unwrap();
 }
}
