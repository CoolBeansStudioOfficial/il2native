// Starts .NET, and tells the test that serves this what goes wrong outside of it.
const say = text => fetch('log', { method: 'POST', body: text });
console.error = console.warn = (...parts) => say('console: ' + parts.join(' '));

try {
    const { dotnet } = await import('./_framework/dotnet.js');
    await dotnet.withApplicationArguments(location.origin + '/').create().then(runtime => runtime.runMain());
} catch (problem) {
    await say(`FAIL ${problem} ${problem.stack}`);
}

await say('end');
