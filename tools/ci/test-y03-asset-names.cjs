// Run with: node --test tools/ci/test-y03-asset-names.cjs
// The shipped workflow is the code under test. No credentials or file blobs.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const yaml = fs.readFileSync(path.join(__dirname, '../../.github/workflows/y03-runtime-asset-names.yml'), 'utf8').replace(/\r\n/g, '\n');
const marker = '          script: |\n';
assert.equal(yaml.split(marker).length, 2);
const source = yaml.split(marker)[1].trimEnd().split('\n').map(line => {
  assert.ok(line.startsWith('            '));
  return line.slice(12);
}).join('\n');
const run = new (Object.getPrototypeOf(async function() {}).constructor)('github', 'context', 'core', source);
const pinned = '3732e6de7987b5ac5627b50941465528770bd637';
const before = 'a'.repeat(40), head = 'b'.repeat(40), zero = '0'.repeat(40);
const paths = ['samples/SampleGateway/Data/.jwt-secret', 'src/Industrial.Gateway.Host/Data/.jwt-secret',
  'src/Industrial.Gateway.Host/gateway-store.db'];
const row = (path, id = '1', mode = '100644', type = 'blob') => ({path, sha: id.repeat(40), mode, type});
const base = [...paths.map((p, i) => row(p, String(i + 1))), row('README.md', '4')];
async function exercise({previous=base, current=base, original=base, baseRef=before, pr=false, changeResponse=x=>x}={}) {
  const trees = new Map([[pinned, original], [before, previous], [head, current]]);
  const ids = new Map([[pinned,'5'.repeat(40)], [before,'6'.repeat(40)], [head,'7'.repeat(40)]]);
  const messages = [], calls = [], api = {
    getCommit: async p => {
      calls.push('commit'); assert.ok(trees.has(p.commit_sha));
      return {data: {sha:p.commit_sha, tree:{sha:ids.get(p.commit_sha)}}};
    },
    getTree: async p => {
      calls.push('tree'); assert.equal(p.recursive, '1');
      const ref = [...ids].find(([, v]) => v === p.tree_sha)?.[0];
      return {data: changeResponse({sha:p.tree_sha, truncated:false, tree:trees.get(ref)}, ref)};
    }
  };
  const context = {repo:{owner:'fixture',repo:'fixture'}, sha:head, eventName:pr?'pull_request':'push',
    payload:pr?{pull_request:{base:{sha:baseRef}}}:{before:baseRef}};
  await run({rest:{git:api}}, context, {info:m=>messages.push(m)});
  assert.equal(messages.length, 1);
  assert.match(messages[0], /not a release-image or history check/);
  assert.ok(!messages[0].includes('.jwt-secret') && !messages[0].includes('gateway-store.db'));
  return calls;
}
test('unchanged legacy same path/object passes; push and merge tree of PR', async () => {
  for (const pr of [false,true]) assert.equal((await exercise({pr})).length, 6);
});
test('first push uses pinned baseline; no extra tree read', async () =>
  assert.equal((await exercise({baseRef:zero})).length, 4));
test('removal of protected assets is allowed; unrelated changes are allowed', async () =>
  exercise({current:[row('README.md','9')]}));
test('restoration fails even when original object and path match', async () =>
  assert.rejects(exercise({previous:base.slice(1)}), /Rejected.*: 1\./));
test('changes of original object, mode or type fail', async () => {
  for (const item of [row(paths[0],'9'),row(paths[0],'1','100755'),row(paths[0],'1','120000'),row(paths[0],'1','160000','commit')])
    await assert.rejects(exercise({current:[item,...base.slice(1)]}), /Rejected.*: 1\./);
});
test('new protected locations/case variants/sidecars/temp are rejected without disclosing paths', async () => {
  const protectedPaths = ['nested/.jwt-secret','Data/.JWT-SECRET.ABC.TMP','GATEWAY-STORE.DB',
    'p/gateway-store.db-wal','p/gateway-store.db-shm','p/gateway-store.db-journal','p/.jwt-secret. '];
  const err = await exercise({current:[...base,...protectedPaths.map(p=>row(p))]}).catch(e=>e);
  assert.match(err.message, /Rejected.*: 7\./);
  for (const p of protectedPaths) assert.ok(!err.message.includes(p));
});
test('unrelated names are not blocked', async () => exercise({current:[...base,row('jwt-secret.txt'),
  row('not-gateway-store.db'),row('README/.jwt-secret-example')]}));
test('empty or untrusted pinned inventory fails closed', async () => {
  await assert.rejects(exercise({original:[]}), /Missing or truncated/);
  await assert.rejects(exercise({original:[...base,row('extra/.jwt-secret')]}), /legacy inventory/);
});
test('truncated/malformed trees, missing revision and duplicate protected path fail closed', async () => {
  await assert.rejects(exercise({changeResponse:x=>({...x,truncated:true})}), /Missing or truncated/);
  await assert.rejects(exercise({changeResponse:x=>({...x,sha:zero})}), /Missing or truncated/);
  await assert.rejects(exercise({baseRef:undefined,pr:true,changeResponse:x=>({...x,tree:[{}]})}), /Incomplete/);
  await assert.rejects(exercise({baseRef:'not-a-commit'}), /invalid Git revision/);
  await assert.rejects(exercise({current:[...base,base[0]]}), /Duplicate protected/);
});
