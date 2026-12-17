/* Set these to verified public ProjectProgress URLs before deployment. */
const release = Object.freeze({
  repository: "https://github.com/ojeshfr/ProjectProgress",
  windowsDownload: "https://github.com/ojeshfr/ProjectProgress/releases/download/v1.0.1/ProjectProgress-Flux-v1.0.1-windows-x64.zip"
});
const github = value => {
  if (!value) return null;
  let url;
  try { url = new URL(value); } catch { return null; }
  return url.origin === "https://github.com" && !url.username && !url.password &&
    !url.search && !url.hash ? url : null;
};
const repo = github(release.repository);
const address = repo?.pathname.match(/^\/([a-z0-9](?:[a-z0-9-]{0,37}[a-z0-9])?)\/([a-z0-9_.-]+)\/?$/i);
if (address && !/^github(?:\.com)?$/i.test(address[1]) && !/\.git$/i.test(address[2])) {
  const repoPath = "/" + address[1] + "/" + address[2];
  const reveal = (id, url) => {
    const anchor = document.getElementById(id);
    anchor.href = url.href;
    anchor.hidden = false;
  };
  reveal("repo", repo);
  const download = github(release.windowsDownload);
  const prefix = repoPath + "/releases/";
  if (download && download.pathname.toLowerCase().startsWith(prefix.toLowerCase()) &&
    /^(?:tag\/[^/]+|download\/[^/]+\/[^/]+)$/.test(download.pathname.slice(prefix.length))) {
    reveal("download", download);
  }
}