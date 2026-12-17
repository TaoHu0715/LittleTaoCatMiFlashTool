const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, '../../源码/Services/WebUiBridge.cs'), 'utf8');
const script = source.split('public const string ShimScript = """')[1].split('""";')[0];
const posted = [];
let receive;
let syncCalls = 0;
const windowListeners = {};
const context = {
  console, setTimeout, clearTimeout,
  addEventListener: (name, callback) => { windowListeners[name] = callback; },
  chrome: { webview: {
    postMessage: text => posted.push(JSON.parse(text)),
    addEventListener: (name, callback) => { assert.equal(name, 'message'); receive = callback; },
    hostObjects: { sync: { littleTaoCat: {
      ExecSync: command => { syncCalls++; return `sync:${command}`; },
      ModuleInfoSync: () => '{"id":"device_faker","name":"设备伪装","moduleDir":"/data/adb/modules/device_faker"}',
      ListPackagesSync: type => type === 'user' ? '["com.example.app"]' : '["com.android.settings"]',
      GetPackagesInfoSync: () => '[{"packageName":"com.example.app","appLabel":"Example"}]',
      SaveDownload: () => {},
      OpenExternal: url => /^https?:\/\//.test(url) ? url : '',
      StartChunkedDownload: (name) => `https://blob-download.kernelsu.internal/id/${name}`,
      WriteDownloadChunk: () => true,
      CompleteChunkedDownload: () => true,
      CancelChunkedDownload: () => {},
      IoSync: (method, path, args) => {
        const parsed = JSON.parse(args || '[]');
        if (method === 'exists') return 'true';
        if (method === 'getPath') return JSON.stringify(path);
        if (method === 'inputOpen') return '"stream-1"';
        if (method === 'inputRead') return '"aGVsbG8="';
        if (method === 'inputClose') return 'true';
        return JSON.stringify(parsed[0] || false);
      }
    } } }
  }}
};
context.window = context;
vm.createContext(context);
vm.runInContext(script, context);
async function reply(message, result) {
  receive({data: {id: message.id, result}});
  await Promise.resolve();
  await Promise.resolve();
}
async function run() {
  let result;
  windowListeners.error({message: 'sample failure', filename: 'module.js', lineno: 7});
  const diagnostic = posted.at(-1);
  assert.equal(diagnostic.method, 'console');
  assert.equal(diagnostic.args.message, 'sample failure');
  assert.equal(diagnostic.args.source, 'module.js');
  assert.equal(diagnostic.args.line, 7);
  const syncStart = posted.length;
  assert.equal(context.ksu.exec('id -u'), 'sync:id -u', 'Legacy one-argument exec is synchronous and returns stdout.');
  assert.equal(syncCalls, 1);
  assert.equal(posted.length, syncStart, 'Synchronous exec uses the host object instead of async postMessage.');
  assert.deepEqual(JSON.parse(context.ksu.moduleInfo()), {
    id: 'device_faker', name: '设备伪装', moduleDir: '/data/adb/modules/device_faker'
  });
  assert.equal(context.ksu.pm().version, 1);
  assert.deepEqual(JSON.parse(context.ksu.pm().listPackages('user')), ['com.example.app']);
  assert.deepEqual(JSON.parse(context.ksu.getPackagesInfo(['com.example.app'])), [
    {packageName: 'com.example.app', appLabel: 'Example'}
  ]);
  const io = context.ksu.io();
  assert.equal(io.support, true);
  assert.equal(io.version, 1);
  assert.equal(io.File('/data/adb/modules/device_faker/module.prop').exists(), true);
  assert.equal(io.File('/data/adb/modules/device_faker').getPath(), '/data/adb/modules/device_faker');
  const input = io.FileInputStream();
  const streamId = input.open('/data/adb/modules/device_faker/module.prop');
  assert.equal(streamId, 'stream-1');
  assert.equal(input.read(streamId), 'aGVsbG8=');
  assert.equal(input.close(streamId), true);
  assert.equal(typeof context.ksu_download.save, 'function');
  assert.equal(context.ksu_download.startChunkedDownload('backup.bin', 'application/octet-stream'),
    'https://blob-download.kernelsu.internal/id/backup.bin');
  assert.equal(context.ksu_download.writeDownloadChunk('id', 'YQ=='), true);
  assert.equal(context.ksu_download.completeChunkedDownload('id'), true);
  assert.equal(context.ksu_download.openExternal('https://example.com'), undefined);
  context.exec_callback = (...args) => result = args;
  context.ksu.exec('cat /data/adb/device_faker/config/config.toml', '{}', 'exec_callback');
  const cat = posted.at(-1);
  assert.equal(cat.method, 'exec');
  await reply(cat, {errno: 0, stdout: '[templates.real]\nmodel="手机模板"', stderr: ''});
  assert.equal(result[0], 0);
  assert.match(result[1], /手机模板/);
  context.exec_callback = (...args) => result = args;
  context.ksu.exec('id -u', 'exec_callback');
  const callbackExec = posted.at(-1);
  assert.equal(callbackExec.method, 'exec');
  await reply(callbackExec, {errno: 0, stdout: '0\n', stderr: ''});
  assert.deepEqual(result, [0, '0\n', '']);
  const asyncStart = posted.length;
  const promiseExec = context.ksu.exec('id -u', {});
  const promiseMessage = posted.at(-1);
  assert.equal(promiseMessage.method, 'exec', 'SDK-style options still use the asynchronous bridge.');
  await reply(promiseMessage, {errno: 0, stdout: '0\n', stderr: ''});
  assert.equal((await promiseExec).stdout, '0\n');
  assert.equal(posted.length, asyncStart + 1);
  const events = [];
  context.spawn_callback = {
    stdout: {emit: (...args) => events.push(['stdout', ...args])},
    stderr: {emit: (...args) => events.push(['stderr', ...args])},
    emit: (...args) => events.push(args)
  };
  context.ksu.spawn('pm', '["list","packages","-3"]', '{}', 'spawn_callback');
  const packages = posted.at(-1);
  assert.equal(packages.method, 'spawn');
  assert.deepEqual(Array.from(packages.args.argv), ['list', 'packages', '-3']);
  await reply(packages, {errno: 0, stdout: 'package:com.example.real\n', stderr: 'warning'});
  assert.deepEqual(events, [['stdout', 'data', 'package:com.example.real\n'], ['stderr', 'data', 'warning'], ['exit', 0]]);
  context.ksu.spawn('id', '[]', 'spawn_callback');
  const legacySpawn = posted.at(-1);
  assert.equal(legacySpawn.method, 'spawn', 'Legacy three-argument spawn callback is accepted.');
  await reply(legacySpawn, {errno: 0, stdout: 'uid=0\n', stderr: ''});
  assert.ok(events.some(e => e[0] === 'exit' && e[1] === 0));
  context.ksu.spawn('sh /data/adb/modules/micharge_ko/mcb.sh mode status', '[]', '{}', 'spawn_callback');
  const shellSpawn = posted.at(-1);
  assert.equal(shellSpawn.method, 'spawn');
  assert.equal(shellSpawn.args.cmd, 'sh /data/adb/modules/micharge_ko/mcb.sh mode status');
  assert.deepEqual(Array.from(shellSpawn.args.argv), [],
    'Module WebUIs pass complete shell commands through spawn with an empty argv.');
  await reply(shellSpawn, {errno: 0, stdout: '{"eff":"std"}', stderr: ''});
  const streamEvents = [];
  context.stream_callback = {
    stdout: {emit: (event, data) => streamEvents.push(['stdout', event, data])},
    stderr: {emit: (event, data) => streamEvents.push(['stderr', event, data])},
    emit: (event, code) => streamEvents.push([event, code])
  };
  context.ksu.spawn('logcat', '[]', '{}', 'stream_callback');
  const streamingSpawn = posted.at(-1);
  receive({data: JSON.stringify({id: streamingSpawn.id, method: 'spawnData', args: {stream: 'stdout', data: 'live line'}})});
  receive({data: JSON.stringify({id: streamingSpawn.id, method: 'spawnData', args: {stream: 'stderr', data: 'warning'}})});
  assert.deepEqual(streamEvents, [
    ['stdout', 'data', 'live line'],
    ['stderr', 'data', 'warning']
  ], 'spawn forwards native line payloads without inventing chunk-boundary newlines.');
  await reply(streamingSpawn, {errno: 0, stdout: 'live line\n', stderr: 'warning\n'});
  assert.deepEqual(streamEvents.at(-1), ['exit', 0]);
  const pending = context.ksu.exec('pwd', {cwd: '/data/adb/modules/device_faker', env: {LANG: 'zh_CN.UTF-8'}});
  const pwd = posted.at(-1);
  assert.equal(pwd.args.opts.cwd, '/data/adb/modules/device_faker');
  await reply(pwd, {errno: 0, stdout: '/data/adb/modules/device_faker', stderr: ''});
  assert.equal((await pending).errno, 0);
  const messages = posted.length;
  vm.runInContext(script, context);
  assert.equal(posted.length, messages, 'Repeated injection is harmless.');
  context.ksu.spawn('pm', 'bad JSON', '{}', 'spawn_callback');
  await Promise.resolve();
  await Promise.resolve();
  assert.ok(events.some(e => e[0] === 'exit' && e[1] !== 0), 'Invalid parameters complete with an error instead of hanging.');
  console.log('PASS: actual WebUI shim: synchronous exec, callback/Promise options, spawn events, Unicode, errors and reinjection.');
}
run().catch(error => { console.error(error); process.exitCode = 1; });
