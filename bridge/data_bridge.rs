#![cfg_attr(windows,windows_subsystem="console")]
mod progress_core;
mod live_progress;
use std::{env,ffi::OsString,io::{self,Write},path::{Component,Path,PathBuf}};
use live_progress::CheckState;
fn quoted(s:&str)->String{
 let mut q=String::with_capacity(s.len()+2);
 q.push('"');
 use std::fmt::Write;
 for c in s.chars(){
  match c{
   '"' =>q.push_str("\\\""),
   '\\'=>q.push_str("\\\\"),
   c if c<='\u{1f}'=>{let _=write!(q,"\\u{:04x}",c as u32);}
   c=>q.push(c)
  }
 }
 q.push('"');q
}
fn approved_ledger(path:&Path,app:&Path,local:Option<&Path>)->bool{
 if !path.is_absolute()||path.components().any(|c|matches!(c,Component::ParentDir|Component::CurDir)){return false}
 let Some(name)=path.file_name().and_then(|s|s.to_str()) else{return false};
 if name.len()<5||name.len()>80||!name.ends_with(".tsv")||!name.bytes().all(|b|b.is_ascii_alphanumeric()||b"._-".contains(&b)){return false}
 let Some(parent)=path.parent().and_then(|p|p.to_str())else{return false};
 let same=|expected:PathBuf|expected.to_str().is_some_and(|x|x.eq_ignore_ascii_case(parent));
 same(app.join("status"))||local.is_some_and(|d|same(d.join("ProjectProgress").join("status")))
}
fn run(args:Vec<OsString>)->Result<String,String>{
 if args.len()!=2{return Err("Use snapshot <absolute-local-project-folder> or checks <absolute-app-local-ledger-file>.".into())}
 let path=Path::new(&args[1]);
 match args[0].to_str(){
  Some("snapshot")=>{
   let s=progress_core::read_project(path)?;
   let ms=s.milestones.iter().map(|m|format!(r#"{{"id":{},"title":{},"status":{},"evidence":{},"verified":{}}}"#,quoted(&m.id),quoted(&m.title),quoted(&m.status),quoted(&m.evidence),m.verified)).collect::<Vec<_>>().join(",");
   Ok(format!(r#"{{"title":{},"source":{},"milestones":[{}],"truncated":{}}}"#,quoted(&s.title),quoted(&s.source),ms,s.truncated))
  }
  Some("checks")=>{
   let exe=env::current_exe().map_err(|_|"Could not locate the data bridge.".to_owned())?;
   let app=exe.parent().ok_or("Could not locate the application folder.")?;
   let local=env::var_os("LOCALAPPDATA").map(PathBuf::from);
   if !approved_ledger(path,app,local.as_deref()){return Err("Choose a .tsv ledger in the application's status folder.".into())}
   let s=live_progress::LiveReader::default().refresh(path)?.ok_or("No new checkpoint ledger.")?;
   let records=s.checks.iter().map(|r|{
    let status=match r.status{CheckState::Planned=>"planned",CheckState::Active=>"active",CheckState::Verified=>"verified"};
    format!(r#"{{"id":{},"milestone":{},"title":{},"status":{},"evidence":{},"verified_at":{}}}"#,quoted(&r.id),quoted(&r.milestone),quoted(&r.title),quoted(status),quoted(&r.evidence),quoted(&r.verified_at))
   }).collect::<Vec<_>>().join(",");
   Ok(format!(r#"{{"updated_at":{},"checks":[{}],"verified_count":{},"planned_count":{}}}"#,quoted(&s.updated_at),records,s.verified_count(),s.planned_count()))
  }
  _=>Err("Unknown command; use snapshot or checks.".into())
 }
}
fn main(){
 let result=run(env::args_os().skip(1).collect());
 let (json,code)=match result{Ok(x)=>(x,0),Err(x)=>(format!(r#"{{"error":{}}}"#,quoted(&x)),2)};
 if writeln!(io::stdout().lock(),"{json}").is_err(){std::process::exit(3)}
 if code!=0{std::process::exit(code)}
}
#[cfg(test)]mod tests{
 use super::*;
 #[test]fn escape_controls(){assert_eq!(quoted("a\"\\\n\t\r\0中"),r#""a\"\\\u000a\u0009\u000d\u0000中""#);}
 #[test]fn snapshot_json_reports_truncation(){
  let dir=env::current_dir().unwrap().join(format!("release-json-{}",std::process::id()));
  std::fs::create_dir_all(&dir).unwrap();
  for (count,end) in [(1,r#"],"truncated":false}"#),(151,r#"],"truncated":true}"#)]{
   std::fs::write(dir.join("PROGRESS.md"),"- [x] A\n".repeat(count)).unwrap();
   let json=run(vec!["snapshot".into(),dir.clone().into_os_string()]).unwrap();
   assert!(json.ends_with(end),"{count}");
  }
  std::fs::remove_dir_all(dir).unwrap();
 }
 #[cfg(windows)]#[test]fn ledger_is_scoped(){
  let d=Path::new(r"D:\App");
  assert!(approved_ledger(Path::new(r"D:\App\status\check.tsv"),d,None));
  assert!(!approved_ledger(Path::new(r"D:\App\status\..\check.tsv"),d,None));
  assert!(!approved_ledger(Path::new(r"D:\App\checks.tsv"),d,None));
  assert!(!approved_ledger(Path::new(r"D:\App\status\sub\check.tsv"),d,None));
  assert!(!approved_ledger(Path::new(r"D:\App\status\check.tsv:secret.tsv"),d,None));
 }
}
