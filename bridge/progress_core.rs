use std::{io::Read,path::Path};
// truncated: a read limit left notes unexamined or records unlisted, so counts must not be read as overall completion.
#[derive(Clone,Debug)] pub struct Snapshot{pub title:String,pub source:String,pub milestones:Vec<Milestone>,pub truncated:bool}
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
// Returns the text read and whether the file went past the size limit.
fn doc(root:&Path,p:&str)->Result<Option<(String,bool)>,String>{
 let joined=root.join(p);
 match std::fs::symlink_metadata(&joined){
  Ok(_)=>{},
  Err(e) if e.kind()==std::io::ErrorKind::NotFound=>return Ok(None),
  Err(_)=>return Err(format!("Cannot inspect {p}; overall progress is unknown.")),
 }
 let fail=||format!("Cannot safely read {p}; overall progress is unknown.");
 if !allowed(&joined)||!joined.parent().is_some_and(allowed){return Err(fail())}
 let resolved=joined.canonicalize().map_err(|_|fail())?;
 if !resolved.starts_with(root)||!resolved.is_file(){return Err(fail())}
 let mut bytes=vec![];
 std::fs::File::open(resolved).map_err(|_|fail())?.take(65537).read_to_end(&mut bytes).map_err(|_|fail())?;
 // A line cut at the size limit could lose its qualifier and read as verified.
 let cut=bytes.len()>65536;
 let text=if bytes.starts_with(&[0xff,0xfe])||bytes.starts_with(&[0xfe,0xff]){
  let le=bytes[0]==0xff;
  if !cut&&(bytes.len()-2)%2!=0{return Err(format!("Invalid UTF-16 in {p}; overall progress is unknown."))}
  let mut units:Vec<u16>=bytes[2..].chunks_exact(2).map(|c|if le{u16::from_le_bytes([c[0],c[1]])}else{u16::from_be_bytes([c[0],c[1]])}).collect();
  if cut{units.truncate(units.iter().rposition(|&u|u==10).map(|i|i+1).unwrap_or(0));}
  String::from_utf16(&units).map_err(|_|format!("Invalid UTF-16 in {p}; overall progress is unknown."))?
 }else{
  if cut{bytes.truncate(bytes.iter().rposition(|&b|b==b'\n').unwrap_or(0));}
  String::from_utf8(bytes).map_err(|_|format!("Invalid UTF-8 in {p}; overall progress is unknown"))?
 };
 Ok(Some((text,cut)))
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
 let mut out=Snapshot{title,source:"No structured evidence. Add a status table or checklist to docs/PROGRESS.md.".into(),milestones:vec![],truncated:false};
 for p in ["docs/PROGRESS.md","PROGRESS.md","docs/ROADMAP.md","ROADMAP.md"]{
  if let Some((raw,cut))=doc(&root,p)?{
   // Stays set when falling back: the oversized file may hold open items past the limit.
   out.truncated|=cut;
   let mut rows=parse(&raw);
   if !rows.is_empty(){
    out.truncated|=rows.len()>150;
    rows.truncate(150);
    out.source=format!("Recorded in {p}. Completion is by recorded item count, not effort.");out.milestones=rows;break
   }
  }
 }
 if out.truncated{
  out.source=if out.milestones.is_empty(){"A notes file exceeds the 64 KiB read limit and no milestones were found in the part read. Overall progress is unknown."}
   else{"Partial data: a read limit was reached, so overall progress is unknown."}.into();
 }
 Ok(out)
}
fn strip_list_marker(s:&str)->Option<&str>{
 let number=s.trim_start_matches(|c:char|c.is_ascii_digit());
 match s.len()-number.len(){
  0=>s.strip_prefix(['-','*','+']),
  1..=9=>number.strip_prefix(['.',')']),
  _=>None,
 }
}
// Returns the checkbox mark and text of a Markdown task list line.
fn task(l:&str)->Option<(char,&str)>{
 let rest=strip_list_marker(l)?;
 let mut c=rest.strip_prefix([' ','\t'])?.trim_start_matches([' ','\t']).strip_prefix('[')?.chars();
 let mark=c.next()?;
 let text=c.as_str().strip_prefix(']')?.strip_prefix([' ','\t'])?.trim();
 (matches!(mark,'x'|'X'|' '|'-'|'~'|'/')&&!text.is_empty()).then_some((mark,text))
}
// Returns the character, run length and remainder of a code fence line.
fn fence(l:&str)->Option<(char,usize,&str)>{
 let c=l.chars().next().filter(|&c|c=='`'||c=='~')?;
 let rest=l.trim_start_matches(c);
 let n=l.len()-rest.len();
 (n>=3).then_some((c,n,rest.trim()))
}
fn separator(l:&str)->bool{l.starts_with('|')&&l.contains('-')&&l.chars().all(|c|matches!(c,'|'|'-'|':'|' '|'\t'))}
// Tracks unclosed HTML comments while ignoring matched inline backtick spans.
fn comment_open(mut rest:&str,mut open:bool)->bool{
 while !rest.is_empty(){
  if open{
   let Some(end)=rest.find("-->") else{return true};
   rest=&rest[end+3..];open=false;
  }else if let Some(pos)=rest.bytes().position(|b|b==b'`'||b==b'<'){
   let tail=&rest[pos..];
   if tail.starts_with("<!--"){rest=tail;open=true}
   else if tail.starts_with('`'){
    let n=tail.bytes().take_while(|&b|b==b'`').count();
    let after=&tail[n..];
    let mut i=0;
    rest=loop{
     let Some(rel)=after[i..].find('`')else{break after};
     let j=i+rel;
     let m=after[j..].bytes().take_while(|&b|b==b'`').count();
     if m==n{break &after[j+m..]}
     i=j+m;
    };
   }else{rest=&tail[1..]}
  }else{return false}
 }
 open
}
fn indent_cols(l:&str)->usize{
 let mut cols=0;
 for b in l.bytes(){match b{b' '=>cols+=1,b'\t'=>cols+=4-(cols%4),_=>break}}
 cols
}
fn is_thematic_break(l:&str)->bool{
 let mut bytes=l.bytes().filter(|&b|b!=b' '&&b!=b'\t');
 let Some(first@(b'-'|b'*'|b'_'))=bytes.next() else{return false};
 let mut n=1usize;
 for b in bytes{if b!=first{return false}n+=1;}
 n>=3
}
fn list_content_col(raw:&str,l:&str,indent:usize)->Option<usize>{
 if is_thematic_break(l){return None}
 let s=raw.trim_start_matches([' ','\t']);
 let rest=strip_list_marker(s)?;
 if !rest.starts_with([' ','\t']){return None}
 let marker_end=indent+(s.len()-rest.len());
 let (mut col,mut after)=(marker_end,rest);
 while let Some(&b)=after.as_bytes().first(){
  match b{b' '=>col+=1,b'\t'=>col+=4-(col%4),_=>break}
  after=&after[1..];
 }
 Some(if after.is_empty()||col-marker_end>4{marker_end+1}else{col})
}
fn list_opens_indented_code(raw:&str,l:&str,indent:usize)->bool{
 if is_thematic_break(l){return false}
 let s=raw.trim_start_matches([' ','\t']);
 let Some(rest)=strip_list_marker(s) else{return false};
 if !rest.starts_with([' ','\t']){return false}
 let marker_end=indent+(s.len()-rest.len());
 let (mut col,mut after)=(marker_end,rest);
 while let Some(&b)=after.as_bytes().first(){
  match b{b' '=>col+=1,b'\t'=>col+=4-(col%4),_=>break}
  after=&after[1..];
 }
 !after.is_empty()&&col-marker_end>4
}

fn parse(raw:&str)->Vec<Milestone>{
 const STATES:&[&str]=&["verified locally","verified","implemented","tested","complete","completed","done","in progress","blocked","not started","deferred","pending","open","todo","planned","failed","rolled back","reverted"];
 let mut out=vec![];
 let mut code:Option<(char,usize,Option<usize>)>=None;
 let mut comment=false;
 let mut pre:Option<Option<usize>>=None;
 let pre_open=|s:&str|s.as_bytes().strip_prefix(b"<").is_some_and(|b|[&b"pre"[..],&b"script"[..],&b"style"[..],&b"textarea"[..]].iter().any(|&t|b.get(..t.len()).is_some_and(|p|p.eq_ignore_ascii_case(t))&&matches!(b.get(t.len()),None|Some(b' '|b'\t'|b'>'))));
 let pre_close=|s:&str|s.as_bytes().split(|&c|c==b'<').skip(1).any(|r|r.strip_prefix(b"/").is_some_and(|q|[&b"pre>"[..],&b"script>"[..],&b"style>"[..],&b"textarea>"[..]].iter().any(|&t|q.get(..t.len()).is_some_and(|w|w.eq_ignore_ascii_case(t)))));
 let mut indented_code=false;
 let mut after_blank=true;
 let mut list_cols:Vec<usize>=vec![];
 // table: inside a pipe table. status_table: its second header cell is "Status".
 let (mut table,mut status_table)=(false,false);
 let mut lines=raw.trim_start_matches('\u{feff}').lines().peekable();
 while let Some(raw_line)=lines.next(){
 let l=raw_line.trim();
 if let Some(list_col)=pre{
  table=false;status_table=false;
  if l.is_empty(){after_blank=false;continue}
  let indent=indent_cols(raw_line);
  if list_col.is_some_and(|col|indent<col){
   pre=None;
  }else{
   if pre_close(l){pre=None}
   after_blank=false;
   continue
  }
 }
 if let Some((c,n,list_col))=code{
  if l.is_empty(){after_blank=false;continue}
  let indent=indent_cols(raw_line);
  if list_col.is_some_and(|col|indent<col){
   code=None;
  }else{
   if list_col.map_or(true,|col|indent<=col+3)
    &&fence(l).is_some_and(|(d,m,rest)|d==c&&m>=n&&rest.is_empty()){code=None}
   after_blank=false;
   continue
  }
 }
 if comment{
  table=false;status_table=false;after_blank=false;
  comment=comment_open(l,true);
  continue
 }
 if l.is_empty(){table=false;status_table=false;indented_code=false;after_blank=true;continue}
 let indent=indent_cols(raw_line);
 list_cols.retain(|&col|col<=indent);
 let code_indent=list_cols.last().map_or(4,|&col|col+4);
 if indented_code{if indent>=code_indent{continue}indented_code=false;}
 if after_blank&&indent>=code_indent{indented_code=true;after_blank=false;continue}
 after_blank=false;
 if let Some(col)=list_content_col(raw_line,l,indent){
  list_cols.push(col);
  if list_opens_indented_code(raw_line,l,indent){
   table=false;status_table=false;indented_code=true;continue
  }
  if let Some((c,n,info))=strip_list_marker(l)
   .and_then(|rest|fence(rest.trim_start_matches([' ','\t']))){
   if c=='~'||!info.contains('`'){code=Some((c,n,Some(col)));table=false;status_table=false;continue}
  }
 }
 if l.starts_with("<!--"){
  table=false;status_table=false;comment=comment_open(l,false);continue
 }
 if let Some((c,n,info))=fence(l){
  if c=='~'||!info.contains('`'){code=Some((c,n,list_cols.last().copied()));table=false;status_table=false;continue}
 }
 if indent<code_indent&&pre_open(l){
  table=false;status_table=false;pre=if pre_close(l){None}else{Some(list_cols.last().copied())};continue
 }
 comment=comment_open(l,false);
 if !l.starts_with('|'){
  table=false;status_table=false;
  if let Some((mark,v))=task(l){
   let done=mark=='x'||mark=='X';
   out.push(new("",v,if done{"Done"}else{"Open"},"",done));
  }
 }else if !separator(l){
  let f:Vec<_>=l.trim_matches('|').split('|').map(|s|s.trim().trim_matches('*')).collect();
  if !table&&lines.peek().is_some_and(|n|separator(n.trim())){
   table=true;status_table=f.get(1).is_some_and(|h|h.eq_ignore_ascii_case("status"));
   continue
  }
  table=true;
  let raw_status=f.get(1).copied().unwrap_or("");
  let status=raw_status.to_ascii_lowercase();
  // Every row of a status table counts, so an unfamiliar status cannot drop out of the total.
  let recognized=status_table||STATES.iter().any(|s|status.strip_prefix(s)
   .is_some_and(|rest|!rest.starts_with(|c:char|c.is_alphanumeric())));
  if recognized&&!f[0].is_empty(){
   let yes=["done","complete","completed","verified","verified locally",
    "implemented, verified locally","implemented, tested, verified locally"].contains(&status.as_str());
   let (id,name)=f[0].split_once(' ').filter(|(prefix,_)|prefix.starts_with('M')&&prefix.as_bytes().get(1).is_some_and(u8::is_ascii_digit)).unwrap_or(("",f[0]));
   out.push(new(id,name,raw_status,f.get(2).copied().unwrap_or(""),yes));
  }
 }
 }
 out
}
#[cfg(test)]mod tests{
 use super::*;
 #[test]fn long_ordered_markers_are_not_milestones(){
  for line in ["1234567890. [x] Example","1234567890) [x] Example","0000000001. [x] Leading zero overflow","123456789012345. [ ] Open"]{
   assert!(parse(line).is_empty(),"{line}");
   assert_eq!(list_content_col(line,line,0),None);
  }
 }
 #[test]fn invalid_ordered_markers_do_not_promote_indented_examples(){
  assert!(parse("1234567890. [x] Not a list item\n\n            - [x] Indented code example").is_empty());
  assert_eq!(credit("- [x] Parent\n  1234567890. Not a child item\n\n              - [x] Indented code inside parent"),vec![true]);
 }
 #[test]fn valid_ordered_markers_and_boundaries_remain(){
  for line in ["1. [x] One dot","1) [x] One paren","0. [x] Zero dot","123456789. [x] Nine dot","123456789) [x] Nine paren","000000000. [x] Nine zeros","123456789.\t[x] Nine tab"]{assert_eq!(credit(line),vec![true],"{line}");}
  assert_eq!(credit("123456789. [x] Parent nine\n\n           - [ ] Nested child"),vec![true,false]);
  assert_eq!(credit("123456789) [x] Parent nine paren\n\n               - [x] Indented code in nine paren"),vec![true]);
  assert_eq!(credit("1. [x] Outer\n   1) [ ] Inner\n\n          - [x] Ignored example"),vec![true,false]);
 }
 #[test]fn nested_indented_examples_are_not_progress(){
  assert_eq!(credit("- [ ] Parent\n\n      - [x] Example\n      - [x] Another example\n\n    - [x] Child"),vec![false,true]);
  assert_eq!(credit("10. Parent\n\n        - [x] Code\n\n        - [x] More code\n    - [ ] Actual"),vec![false]);
  assert_eq!(credit("- [ ] Parent\n\n\t\t- [x] Example\n\n  - [x] Child"),vec![false,true]);
  assert_eq!(credit("- [ ] Parent\n  - [ ] Child\n\n        - [x] Example\n\n  - [x] Sibling\n- [ ] End"),vec![false,false,true,false]);
  assert_eq!(credit("- [ ] Parent\n\n      ```\n      <!--\n      | Fake | Done |\n\n  - [x] Child"),vec![false,true]);
 }
 #[test]fn standalone_indented_examples_are_not_progress(){
  assert_eq!(credit("Example:\n\n    - [x] Code\n\n- [ ] Actual"),vec![false]);
  assert_eq!(credit("\u{feff}    - [x] Leading code\n\n- [ ] Actual"),vec![false]);
  assert_eq!(credit("Example:\n\n    - [x] One\n    \n    - [x] Two\n\n- [ ] Actual"),vec![false]);
  assert_eq!(credit("Example:\n\n\t- [x] Tab\n\n \t- [x] Mixed\n\n   - [x] Three spaces"),vec![true]);
  assert_eq!(credit("Example:\n\n    ```\n    <!--\n    | M1 | Done |\n    - [x] Fake\n\n- [ ] Actual"),vec![false]);
 }
 #[test]fn nested_checklists_and_other_blocks_are_preserved(){
  assert_eq!(credit("- [ ] Parent\n\n    - [x] Child"),vec![false,true]);
  assert_eq!(credit("- Phase\n\n    - [x] Child"),vec![true]);
  assert_eq!(credit("10. Phase\n\n    - [x] Child"),vec![true]);
  assert_eq!(credit("Tasks:\n    - [ ] Item"),vec![false]);
  assert_eq!(credit("- [ ] Parent\n\n  ```\n  - [x] Fence\n  ```\n\n    - [x] Child"),vec![false,true]);
  assert_eq!(credit("- [ ] Real\n\n## Example\n\n    - [x] Fake\n\n- [ ] Actual"),vec![false,false]);
  assert_eq!(credit("- [ ] Real\n\n- - -\n\n    - [x] Fake"),vec![false]);
  assert_eq!(credit("  | Milestone | Status |\n  | --- | --- |\n  | M1 | Done |"),vec![true]);
 }
 #[test]fn standalone_html_comments_do_not_count_as_progress(){
  assert_eq!(credit("<!--\n- [x] Example\n| Hidden | Verified | note |\n-->\n- [ ] Actual\n"),vec![false]);
  assert_eq!(credit("<!-- - [x] hidden -->\n<!-->\n<!--->\n<!-- closed --> <!-- second\n- [x] Hidden\n-->\n- [ ] Visible\n<!--\n- [x] hidden through EOF"),vec![false]);
  assert_eq!(credit("<!--\n```\n- [x] hidden\n-->\n- [x] visible\n```\n<!--\n```\n- [ ] visible\n"),vec![true,false]);
  assert_eq!(credit("| Milestone | Status | Date |\n| --- | --- | --- |\n| M1 First | Done | d |\n<!-- break table -->\n| M2 Orphan | CustomUnfamiliarStatus | d |\n<!-- new status table -->\n| Milestone | Status | Date |\n| --- | --- | --- |\n| M3 Second | CustomUnfamiliarStatus | d |"),vec![true,false]);
  assert_eq!(credit("- [x] Visible <!-- note -->\n- [ ] Also visible"),vec![true,false]);
 }
 #[test]fn inline_comments_hide_continuations(){
  assert_eq!(credit("- [ ] Visible <!-- start\n- [x] Hidden\n-->\n- [ ] End"),vec![false,false]);
  assert_eq!(credit("- [ ] Visible <!-- a --> text <!-- b\n- [x] Hidden\n-->\n- [ ] End"),vec![false,false]);
  assert_eq!(credit("<!-- start\n- [x] Hidden\n--> text <!-- second\n- [x] Hidden again\n-->\n- [ ] End"),vec![false]);
  assert_eq!(credit("- [ ] Document `<!--` marker\n- [ ] Double `` `<!--` `` marker\n- [x] Still visible"),vec![false,false,true]);
  assert_eq!(credit("- [ ] Stray ` <!-- start\n- [x] Hidden\n-->\n- [ ] End"),vec![false,false]);
  assert_eq!(credit("```md <!-- start\n- [x] Inside fence\n```\n- [ ] Outside fence"),vec![false]);
  assert_eq!(credit("- [ ] Visible <!-- unclosed to EOF\n- [x] Hidden"),vec![false]);
 }
 #[test]fn malformed_utf8_priority_is_not_credit(){
  let dir=std::env::current_dir().unwrap().join(format!("utf8-source-{}",std::process::id()));
  std::fs::create_dir_all(dir.join("docs")).unwrap();
  let high=dir.join("docs/PROGRESS.md");let low=dir.join("PROGRESS.md");
  std::fs::write(&low,b"- [x] Lower priority\n").unwrap();
  std::fs::write(&high,b"- [x] apparent done \xff\n").unwrap();
  let malformed=read_project(&dir);
  std::fs::write(&high,b"\xef\xbb\xbf- [ ] Valid UTF8 with BOM\n").unwrap();
  let valid=read_project(&dir).unwrap();
  std::fs::remove_file(&high).unwrap();std::fs::remove_file(low).unwrap();
  std::fs::remove_dir(dir.join("docs")).unwrap();std::fs::remove_dir(dir).unwrap();
  assert!(malformed.unwrap_err().contains("Invalid UTF-8 in docs/PROGRESS.md"));
  assert_eq!((valid.completed(),valid.milestones.len()),(0,1));
 }
 #[test]fn utf8_cut_drops_incomplete_line(){
  let dir=std::env::current_dir().unwrap().join(format!("utf8-cut-{}",std::process::id()));
  std::fs::create_dir_all(&dir).unwrap();let p=dir.join("PROGRESS.md");
  let mut raw=b"- [ ] Keep\n".to_vec();raw.extend("x".repeat(65522).as_bytes());
  raw.extend("\u{4e2d}".repeat(5).as_bytes());
  std::fs::write(&p,raw).unwrap();let result=read_project(&dir);std::fs::remove_file(p).unwrap();std::fs::remove_dir(dir).unwrap();
  let x=result.unwrap();assert!(x.truncated);assert_eq!((x.completed(),x.milestones.len()),(0,1));
 }
 #[test]fn utf16_priority_and_malformed(){
  let dir=std::env::current_dir().unwrap().join(format!("utf16-source-{}",std::process::id()));
  std::fs::create_dir_all(dir.join("docs")).unwrap();
  std::fs::write(dir.join("PROGRESS.md"),"- [x] Lower\n").unwrap();
  let p=dir.join("docs/PROGRESS.md");
  for le in [true,false] {
   let mut bytes=if le{vec![0xff,0xfe]}else{vec![0xfe,0xff]};
   for u in "- [ ] Pending\n".encode_utf16(){bytes.extend(if le{u.to_le_bytes()}else{u.to_be_bytes()});}
   std::fs::write(&p,&bytes).unwrap();
   let x=read_project(&dir).unwrap();assert_eq!((x.completed(),x.milestones.len()),(0,1));assert!(x.source.contains("docs/PROGRESS.md"));
  }
  for bytes in [vec![0xff,0xfe,0x41],vec![0xff,0xfe,0x00,0xd8],vec![0xfe,0xff,0xd8,0x00]] {
   std::fs::write(&p,bytes).unwrap();assert!(read_project(&dir).unwrap_err().contains("Invalid UTF-16"));
  }
  std::fs::write(&p,"- [ ] UTF8\n").unwrap();assert_eq!(read_project(&dir).unwrap().completed(),0);
  std::fs::remove_file(p).unwrap();std::fs::remove_file(dir.join("PROGRESS.md")).unwrap();std::fs::remove_dir(dir.join("docs")).unwrap();std::fs::remove_dir(dir).unwrap();
 }
 #[test]fn utf16_cut_drops_incomplete_line(){
  let dir=std::env::current_dir().unwrap().join(format!("utf16-cut-{}",std::process::id()));std::fs::create_dir_all(&dir).unwrap();
  let p=dir.join("PROGRESS.md");let text=format!("- [ ] Kept\n{}","x".repeat(40000));let mut bytes=vec![0xff,0xfe];for u in text.encode_utf16(){bytes.extend(u.to_le_bytes());}std::fs::write(&p,bytes).unwrap();
  let x=read_project(&dir).unwrap();assert!(x.truncated);assert_eq!((x.completed(),x.milestones.len()),(0,1));std::fs::remove_file(p).unwrap();std::fs::remove_dir(dir).unwrap();
 }
 #[test]fn unreadable_priority_source_does_not_fall_back_to_complete(){
  let dir=std::env::current_dir().unwrap().join(format!("priority-source-{}",std::process::id()));
  std::fs::create_dir_all(dir.join("docs/PROGRESS.md")).unwrap();
  std::fs::write(dir.join("PROGRESS.md"),"- [x] Lower priority\n").unwrap();
  let err=read_project(&dir).unwrap_err();
  assert!(err.contains("docs/PROGRESS.md"));
  std::fs::remove_file(dir.join("PROGRESS.md")).unwrap();
  std::fs::remove_dir(dir.join("docs/PROGRESS.md")).unwrap();
  std::fs::remove_dir(dir.join("docs")).unwrap();
  std::fs::remove_dir(dir).unwrap();
 }
 #[test]fn qualified_verification_is_not_credit(){
  let rows=parse("| A | Verified locally | accepted |\n| B | Verified locally, but tests failed | failure |\n| C | Implemented, verified locally, but rolled back | regression |\n| D | Implemented, tested, verified locally | accepted |\n");
  assert_eq!(rows.len(),4);
  assert_eq!(rows.iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true,false,false,true]);
 }
 fn credit(raw:&str)->Vec<bool>{parse(raw).iter().map(|m|m.verified).collect()}
 #[test]fn rollback_and_failure_stay_in_the_total(){
  for s in ["Failed","Rolled back","Reverted","Verified, but rolled back","Verified (tests failed)",
   "Complete - reverted","Done but failing","Verified locally, but tests failed","Verified."]{
   assert_eq!(credit(&format!("| A | {s} |\n")),vec![false],"{s}");
  }
 }
 #[test]fn status_table_counts_every_row(){
  let raw="| Milestone | **Status** | Evidence |\n| :--- | ---: | --- |\n| A | Verified | ok |\n| B | Broken | |\n| C | **Verified** but regressed | |\n| D | | |\n| E |\n";
  assert_eq!(credit(raw),vec![true,false,false,false,false]);
 }
 #[test]fn headers_and_other_tables_are_not_milestones(){
  assert!(parse("| Name | Open questions |\n| --- | --- |\n| A | none |\n").is_empty());
  assert!(parse("| A | Openness |\n| B | Donez |\n").is_empty());
 }
 #[test]fn exact_positive_statuses_earn_credit(){
  for s in ["Done","complete","COMPLETED","Verified","**Verified**","Verified locally",
   "Implemented, verified locally","Implemented, tested, verified locally"]{
   assert_eq!(credit(&format!("| A | {s} |\n")),vec![true],"{s}");
  }
 }
 #[test]fn task_markers_require_separating_whitespace(){
  let raw="- [x]-not-a-checkbox\n- [x] Valid\n+  [ ] Multiple spaces\n*\t[x]\tTab separated\n12.  [~] Numbered open\n";
  assert_eq!(credit(raw),vec![true,false,true,false]);
  assert!(credit("- [x](url)\n-[x] NoSpace\n- [x]  \n- [?] Bad\n").is_empty());
 }
 #[test]fn every_task_marker_counts(){
  let raw="\u{feff}- [ ] A\n* [ ] B\n+ [ ] C\n1. [ ] D\n2) [ ] E\n- [-] F\n- [~] G\n- [/] H\n- [x] I\n* [X] J\n- [link](x)\n";
  assert_eq!(credit(raw),[vec![false;8],vec![true;2]].concat());
 }
 #[test]fn fenced_examples_earn_nothing(){
  let raw="````md\n- [x] A\n```\n| B | Verified |\n````\n~~~\n- [x] C\n~~~\n- [ ] D\n";
  assert_eq!(credit(raw),vec![false]);
 }
 #[test]fn line_cut_at_limit_earns_nothing(){
  let dir=std::env::current_dir().unwrap().join(format!("release-cut-{}",std::process::id()));
  std::fs::create_dir_all(&dir).unwrap();let p=dir.join("PROGRESS.md");
  let (head,cut)=("- [ ] Kept\n","| B | Verified");
  let raw=format!("{head}{}\n{cut} but rolled back |\n","x".repeat(65536-head.len()-cut.len()-1));
  std::fs::write(&p,raw).unwrap();
  assert_eq!(read_project(&dir).unwrap().milestones.len(),1);
  std::fs::remove_file(p).unwrap();std::fs::remove_dir(dir).unwrap();
 }
 fn notes(name:&str,files:&[(&str,&str)])->Snapshot{
  let dir=std::env::current_dir().unwrap().join(format!("release-{name}-{}",std::process::id()));
  std::fs::create_dir_all(dir.join("docs")).unwrap();
  for (p,raw) in files{std::fs::write(dir.join(p),raw).unwrap();}
  let x=read_project(&dir).unwrap();
  std::fs::remove_dir_all(dir).unwrap();x
 }
 fn summary(x:&Snapshot)->(usize,usize,bool){(x.completed(),x.milestones.len(),x.truncated)}
 #[test]fn normal_notes_are_complete_data(){
  let x=notes("normal",&[("docs/PROGRESS.md","- [x] A\n- [ ] B\n")]);
  assert_eq!(summary(&x),(1,2,false));
  assert!(x.source.contains("Completion is by recorded item count"));
 }
 #[test]fn size_limit_is_flagged(){
  let head="- [x] A\n";
  let exact=format!("{head}{}","x".repeat(65536-head.len()));
  assert_eq!(summary(&notes("size-exact",&[("PROGRESS.md",&exact)])),(1,1,false));
  let over=format!("{exact}\n- [ ] Unresolved\n");
  let x=notes("size-over",&[("PROGRESS.md",&over)]);
  assert_eq!(summary(&x),(1,1,true));
  assert!(x.source.starts_with("Partial data"));
 }
 #[test]fn item_limit_is_flagged(){
  let full="- [x] A\n".repeat(150);
  assert_eq!(summary(&notes("items-exact",&[("PROGRESS.md",&full)])),(150,150,false));
  let prose=format!("{full}Closing notes.\n");
  assert_eq!(summary(&notes("items-prose",&[("PROGRESS.md",&prose)])),(150,150,false));
  for (name,extra) in [("items-task","- [ ] Unresolved\n"),("items-row","| Unresolved | Blocked |\n")]{
   assert_eq!(summary(&notes(name,&[("PROGRESS.md",&format!("{full}{extra}"))])),(150,150,true));
  }
 }
 #[test]fn oversized_file_without_records_taints_fallback(){
  let big="x".repeat(65537)+"\n- [ ] Unresolved\n";
  let x=notes("fallback",&[("docs/PROGRESS.md",&big),("PROGRESS.md","- [x] A\n")]);
  assert_eq!(summary(&x),(1,1,true));
  let x=notes("fallback-none",&[("docs/PROGRESS.md",&big)]);
  assert_eq!(summary(&x),(0,0,true));
  assert!(x.source.contains("no milestones were found"));
  let x=notes("priority",&[("docs/PROGRESS.md","- [x] A\n"),("PROGRESS.md",&big)]);
  assert_eq!(summary(&x),(1,1,false));
 }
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

#[cfg(test)]
mod list_opening_code_tests {
 use super::*;
 fn marks(s:&str)->Vec<bool>{parse(s).iter().map(|m|m.verified).collect()}
 #[test] fn excessive_marker_spacing_is_code_not_task(){
  for s in ["-     [x] Example", "1.     [x] Example", "*      [ ] Example", "+ \t  [x] Example"]{assert!(marks(s).is_empty(),"{s:?}");}
 }
 #[test] fn code_continuation_does_not_earn_credit(){
  assert_eq!(marks("-     [x] Example\n      - [x] More code\n\n- [ ] Actual"),vec![false]);
  assert_eq!(marks("1.     [x] Example\n       - [x] More code\n\n2. [ ] Actual"),vec![false]);
 }
 #[test] fn valid_one_to_four_columns_remain_tasks(){
  for n in 1..=4{assert_eq!(marks(&format!("-{}[x] Actual", " ".repeat(n))),vec![true]);}
  for s in ["-\t[x] Actual","1.\t[x] Actual","- [ ] Parent\n  -    [x] Actual"]{assert_eq!(marks(s).last(),Some(&true),"{s:?}");}
 }
}

#[cfg(test)]
mod list_fence_tests {
 use super::*;
 fn rows(s:&str)->Vec<(String,bool)>{parse(s).into_iter().map(|m|(m.title,m.verified)).collect()}
 #[test] fn list_item_opening_fence_is_not_progress(){
  for s in ["- ```markdown\n  - [x] Example\n  ```\n- [ ] Actual", "1. ~~~\n   - [x] Example\n   ~~~\n2. [ ] Actual", "- [ ] Parent\n  - ```\n    - [x] Example\n    ```\n  - [ ] Child"] {
   let actual=rows(s);
   assert!(!actual.iter().any(|r|r.0=="Example"),"{s:?}: {actual:?}");
   assert_eq!(actual.last().map(|r|(r.0.as_str(),r.1)),Some((if s.contains("Parent"){"Child"}else{"Actual"},false)));
  }
 }
 #[test] fn unclosed_list_fence_ends_on_container_exit(){
  let s="- ```markdown\n  - [x] Example\n\n- [ ] Actual";
  assert_eq!(rows(s),vec![("Actual".to_owned(),false)]);
 }
}
#[cfg(test)]
mod list_fence_edge_tests{
 use super::*;
 fn marks(s:&str)->Vec<(String,bool)>{parse(s).into_iter().map(|m|(m.title,m.verified)).collect()}
 #[test]fn closing_fence_indentation_length_and_character_are_bounded(){
  for s in [
   "- ```\n  - [x] A\n      ```\n  - [x] B\n     ```\n- [ ] Actual",
   "- ````\n  - [x] A\n  ```\n  ~~~\n  ```` info\n  - [x] B\n  `````\n- [ ] Actual",
   "- ~~~\n  - [x] A\n\n  - [x] B\n- [ ] Actual",
   "- ```\n  - [x] A\n- ```md\n  - [x] B\n  ```\n- [ ] Actual",
   "10. ~~~\n    - [x] Example\n   - [ ] Actual"
  ]{assert_eq!(marks(s),vec![("Actual".into(),false)],"{s:?}");}
 }
 #[test]fn list_continuation_fence_and_invalid_info_preserve_real_tasks(){
  assert_eq!(marks("- [ ] Parent\n  ```\n  - [x] Example\n- [ ] Actual"),vec![("Parent".into(),false),("Actual".into(),false)]);
  assert_eq!(marks("- ```foo`bar\n  - [x] Nested\n- ```foo\\`bar\n  - [x] Nested2"),vec![("Nested".into(),true),("Nested2".into(),true)]);
 }
}

#[cfg(test)] mod raw_pre_regression {
 use super::*;
 #[test] fn pre_basic_block_and_trailing_task(){assert_eq!(parse("<pre>\n- [x] Example\n</pre>\n- [ ] Real task").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false]);}
 #[test] fn pre_uppercase_attrs_and_unclosed_eof(){assert_eq!(parse("- [x] Real\n<PRE class=\"example\">\n- [x] Sample\n\n- [ ] Sample two").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true]);}
 #[test] fn pre_same_line_close_and_case_insensitive(){assert_eq!(parse("<PrE class=\"x\">- [x] Example</pRe>\n- [ ] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false]);}
 #[test] fn pre_multiline_open_tag(){assert_eq!(parse("<pre\n  class=\"example\">\n- [x] Example\n</pre>\n- [ ] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false]);}
 #[test] fn pre_tab_boundary(){assert_eq!(parse("<pre\tid=\"a\">\n- [x] Example\n</pre>\n- [ ] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false]);}
 #[test] fn pre_rejects_tag_prefix_hyphen_and_self_closing(){assert_eq!(parse("<prefix>\n- [x] One\n</prefix>\n<pre-x>\n- [x] Two\n</pre-x>\n<pre/>\n- [x] Three").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true,true,true]);}
 #[test] fn pre_requires_exact_case_insensitive_close(){assert_eq!(parse("<pre>\n- [x] One\n</prefix>\n- [x] Two\n</pre >\n- [x] Three\n</pre\n- [x] Four\n</PRE> - [x] Five\n- [ ] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false]);}
 #[test] fn pre_ignores_inline_occurrences(){assert_eq!(parse("- [x] Uses <pre> tag\nNote <pre>\n- [ ] Still real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true,false]);}
 #[test] fn pre_top_level_indent_3_opens(){assert_eq!(parse("   <pre>\n- [x] Example\n</pre>\n- [ ] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false]);}
 #[test] fn pre_top_level_indent_4_after_text_ignored(){assert_eq!(parse("Note\n    <pre>\n- [x] Real\n</pre>").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true]);}
 #[test] fn pre_top_level_indent_4_after_blank_stays_indented_code(){assert_eq!(parse("\n    <pre>\n- [x] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true]);}
 #[test] fn pre_list_indent_5_opens_and_preserves_nested_list(){assert_eq!(parse("- [x] Parent\n     <pre>\n  - [x] Example\n  </pre>\n  - [ ] Child").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true,false]);}
 #[test] fn pre_list_indent_6_ignored(){assert_eq!(parse("- Parent\n      <pre>\n  - [x] Real\n  </pre>").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true]);}
 #[test] fn pre_internal_unclosed_fence(){assert_eq!(parse("<pre>\n```md\n- [x] Example\n</pre>\n- [ ] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false]);}
 #[test] fn pre_internal_unclosed_comment(){assert_eq!(parse("<pre>\n<!-- unclosed\n- [x] Example\n</pre>\n- [ ] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false]);}
 #[test] fn pre_same_line_comment_on_open(){assert_eq!(parse("<pre><!-- unclosed\n- [x] Example\n</pre>\n- [ ] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false]);}
 #[test] fn pre_inside_fenced_code(){assert_eq!(parse("```html\n<pre>\n```\n- [x] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true]);}
 #[test] fn pre_inside_html_comment(){assert_eq!(parse("<!--\n<pre>\n-->\n- [x] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true]);}
 #[test] fn pre_multiline_resets_status_table(){assert_eq!(parse("| Task | Status |\n| --- | --- |\n| M1 One | Done |\n<pre>\n| M2 Fake | Unknown |\n</pre>\n| M3 After | Unknown |").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true]);}
 #[test] fn pre_single_line_resets_status_table(){assert_eq!(parse("| Task | Status |\n| --- | --- |\n| M1 One | Done |\n<pre>x</pre>\n| M2 After | Unknown |").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![true]);}
 #[test] fn pre_utf8_boundary_safety(){assert_eq!(parse("<p€\n<pre>\n- [x] Example\n€</pre>\n- [ ] Real").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false]);}
 #[test] fn pre_container_dedent(){assert_eq!(parse("- Parent\n  <pre>\n  - [x] Example\n- [ ] Actual").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false]);}
 #[test] fn pre_container_blank_and_close(){assert_eq!(parse("- Parent\n  <pre>\n  - [x] Example\n\n  - [x] Second example\n  </pre>\n  - [ ] Actual\n- [x] Final").iter().map(|m|m.verified).collect::<Vec<_>>(),vec![false,true]);}
}

#[cfg(test)] mod type1_regressions {
 use super::*;
 #[test] fn raw_script_style_and_textarea_do_not_credit_checklists_or_tables() {
  for (start,end) in [("<script type=\"text/javascript\">","</script>"),("<STYLE>","</style>"),("<textarea>","</TEXTAREA>")] {
   let input=format!("{start}\n\n- [x] Literal sample\n| Faux | Done |\n{end}\n\n- [ ] Actual");
   let result=parse(&input); assert_eq!(result.len(),1,"{start}"); assert!(!result[0].verified);
  }
 }
 #[test] fn type1_end_tag_and_dedent_allow_real_tasks() {
  for input in ["<textarea>\n- [x] Literal\n</STYLE>\n- [ ] Real", "- [ ] Parent\n  <script>\n  - [x] Literal\n- [x] Actual sibling"] {
   let result=parse(input); assert_eq!(result.iter().map(|p|p.verified).collect::<Vec<_>>(),if input.starts_with('-'){vec![false,true]}else{vec![false]});
  }
 }
 #[test] fn nonmatching_tag_prefix_and_same_line_blocks() {
  assert_eq!(parse("<scripture>\n\n- [x] Actual").len(),1);
  assert_eq!(parse("<textarea>literal</textarea>\n- [x] Actual").len(),1);
 }
}
