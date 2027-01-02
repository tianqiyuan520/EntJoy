from pathlib import Path
import re
import subprocess

root = Path(__file__).resolve().parents[2]


def git(*args):
    return subprocess.check_output(['git', '-C', str(root), *args])


refs = [line.strip() for line in git('for-each-ref', '--format=%(refname)', 'refs/heads', 'refs/remotes', 'refs/tags').decode('utf-8').splitlines() if line.strip()]
# Local backup branches/tags are developer snapshots, not published history; they often
# contain pre-cleanup docs/ internal notes. Keep every normal branch, remote and tag.
published = [ref for ref in refs if not re.search(r'(^|/)(backup|codex/backup)(/|[-.]|$)', ref)]
if published:
    tree_args = ['log', *published, '--format=%T']
else:
    tree_args = ['log', 'HEAD', '--format=%T']
trees = set(git(*tree_args).splitlines())
for tree in sorted(trees):
    paths = git('ls-tree', '-r', '--name-only', '-z', tree.decode()).split(b'\0')
    private = [path for path in paths
               if (path.lower() == b'docs' or path.lower().startswith(b'docs/'))
               and not path.lower().startswith(b'docs/public/')]
    if private:
        names = ', '.join(path.decode('utf-8', 'replace') for path in private)
        raise SystemExit(f'Non-public docs in historical tree {tree.decode()}: {names}')
print(f'PASS: {len(trees)} reachable historical trees contain only docs/public paths.')
