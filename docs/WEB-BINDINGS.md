# Web API bindings

How a C# Web API (a package generated from WebIDL, outside il2wasm) reaches the browser through il2wasm (SPEC 8.2: a
package gives C# the page through host imports; no runtime, no GC). The owner approved this design on 2026-12-05.

il2wasm holds no WebIDL and no web-specific knowledge. The package declares each Web API member as an ordinary P/Invoke
with an attribute that says what kind of member it is; the compiler keeps the members the program reaches and connects
each one to the browser through a **binding backend** chosen per build. Today the backend is JavaScript glue; when
WebAssembly gets standard direct access to Web APIs, a native backend can replace it with no change to C# code or to
packages. Names are taken at face value: the compiler never looks an interface or a member up.

Code: `src/Il2Wasm/IL/Lower/WebBindings.cs` (the binding stage and the stubs), `src/Il2Wasm/IL/Lower/WebBindingJs.cs` (the
JavaScript backend), `src/Il2Wasm/Upstream/System.Private.CoreLib/Boundary/WebBinding.cs` (the runtime's side: strings
from the host, promises), `src/Il2Wasm.Interop` (the attributes, for packages that do not define their own). Check:
`node tools/web-bindings-check.mjs` (tests/Packages/WebBindingProbe).

## 1. Declaring a member

```csharp
using System.Runtime.InteropServices;
using Il2Wasm.Interop;

[DllImport("web", EntryPoint = "Element.setAttribute"), WasmImportLinkage, WebMember(WebMemberKind.Method)]
static extern void SetAttribute(JSHandle self, string name, string value);
```

- The declaration is target-neutral: no JavaScript. The library name is the package's choice (`web` by convention); the
  entry point is `Interface.member`.
- `WebMemberKind`:

  | Kind | Entry | Parameters | What it is |
  |---|---|---|---|
  | `Method` | `Interface.member` | `self`, then the arguments | `self.member(args)` |
  | `Getter` | `Interface.member` | `self` | `self.member` |
  | `Setter` | `Interface.member` | `self`, the value | `self.member = value` |
  | `Constructor` | `Interface` or `Interface.anything` | the arguments | `new Interface(args)` |
  | `StaticMethod` | `Interface.member` | the arguments | `Interface.member(args)` |
  | `StaticGetter` | `Interface.member` | none | `Interface.member` |
  | `StaticSetter` | `Interface.member` | the value | `Interface.member = value` |
  | `Release` | any (by convention `JSHandle.release`) | one `JSHandle` | lets go of the host's reference (section 3) |

  `Interface` is a name in the page's global scope. The global object itself is `globalThis`, so a static getter with
  entry `globalThis.document` gives the document and `globalThis.window` the window.
- `WebMember(kind) { Identity = true }`: a member whose result is a `JSHandle` gives the same handle for the same host
  object while a handle to it is held (section 3). Off by default.
- The compiler recognizes `Il2Wasm.Interop.WebMemberAttribute`, `Il2Wasm.Interop.WebMemberKind`,
  `Il2Wasm.Interop.JSHandle`, `Il2Wasm.Interop.JSBodyAttribute` and `Il2Wasm.Interop.JSException` **by full name**, as
  NativeAOT recognizes attributes by name, so a package may define them itself (the same namespace and names, in its own
  assembly). `src/Il2Wasm.Interop` ships them (`Il2Wasm.Interop.dll`, or its single source file to include) for packages
  that would rather not. The kinds are compared by value: Method 0, Getter 1, Setter 2, Constructor 3, StaticMethod 4,
  StaticGetter 5, StaticSetter 6, Release 7. `JSHandle` is a struct of one `int` field.
- A P/Invoke with `[WasmImportLinkage]` and neither attribute is a host import as before (docs/PACKAGES.md, "Host imports
  from a package"): its package's `<module>.imports.mjs` implements it.

### Types the binding understands

| C# | Crossing (JavaScript backend) | Host value |
|---|---|---|
| `int`, `uint`, `short`, `ushort`, `sbyte`, `byte`, `nint`, `nuint`, enums | i32 | Number |
| `long`, `ulong` | i64 | Number (as WebIDL's `long long`) |
| `float`, `double` | f32, f64 | Number |
| `bool` | i32 | Boolean |
| `string` (and `string?`) | the string object's address; the glue reads its UTF-16 chars in place | String, or `null` for null |
| `JSHandle` | i32, a slot of the glue's handle table; 0 is null | the object, or `null`/`undefined` |
| `Span<T>`, `ReadOnlySpan<T>`, `T[]` of a number type | address and length | a typed array over the module's memory (made at the call, so a memory that grew is seen) |
| a delegate type whose parameters and result are in this table | the delegate, kept alive by the host | a function (section 2.3) |
| `Task`, `Task<T>` (T in this table, not a span or a delegate) | a promise id | a Promise, settled through an export |
| `void` | nothing | `undefined` |

A string result is a new string the glue writes into the module's memory. Spans, arrays and delegates are parameters
only. A null string is `null`; `undefined` from the host is null too. Anything else (a class, a struct other than
`JSHandle`, `char`, `ref`) is a build warning (IL2W1006) and the member throws `NotSupportedException`, as an unsupported
P/Invoke does.

### The escape hatch: `[JSBody]`

```csharp
[DllImport("web", EntryPoint = "add"), WasmImportLinkage, JSBody("return a + b;")]
static extern int Add(int a, int b);
```

A P/Invoke that is not a Web API member may carry its JavaScript: the body of a function whose parameters are the C#
parameters' names, marshalled as the table says (a `JSHandle` is the object, a string a String). Only the JavaScript
backend reads it; a native backend reports it unsupported.

## 2. The binding stage

After reachability, while lowering reaches calls: each reached P/Invoke with `WebMember` or `JSBody` becomes a
**binding**: its identity (entry, kind, identity flag, JSBody text), its C# signature and its marshalling plan
(`WebBindings.cs`). A P/Invoke that is never reached is never lowered, so its member is in neither the module's imports
nor the glue. The backend (`IWebBindingBackend`) turns a binding into

- a module import (module, field, WASM type), which the stub calls, and
- host-side code, written once lowering is done, from the bindings of the final round only.

The rest of the compiler sees only the imports the backend chose. The backend is chosen per build:
`il2wasm ... --web-binding js` (the default, and today the only one). The interface is the extension point for a native
backend.

### 2.1 The JavaScript backend

- Imports: module `web.glue`, one field per binding: `<entry>/<kind letter>/<plan>`, e.g.
  `Element.setAttribute/m/hss` (the plan is one letter per parameter, then the result: `i` i32, `j` i64, `f` f32,
  `d` f64, `b` bool, `s` string, `h` handle, `B`..`D` spans, `c` delegate, `t` task, `v` void). Two declarations of one
  member with different signatures (WebIDL overloads) are two bindings.
- `web.glue.mjs`, written beside the module: one function per reached binding, generated from the kind and the
  signature (UTF-16 decoding, handle lookups, `this`, promise and callback wrapping), the handle table, the release
  import, and the helpers they use, nothing else. It is listed in the module's `il2wasm.hostimports` section
  (`web.glue\tweb.glue.mjs`), so every host loads it as it loads a package's `<module>.imports.mjs`
  (`host/natives.mjs`): its default export takes `{ memory, exports }` and returns the functions.
- The output is deterministic: the functions in the order of their field names, nothing taken from the clock or the
  machine.
- Strings: the stub passes the string's own address, nothing copied (the caller holds the string for the call). The glue
  reads the length and decodes the chars from a view of the memory made again only when the memory grew: short strings
  eight chars to a `String.fromCharCode` call, long ones in chunks (a TextDecoder refuses a view of shared memory in a
  browser). A string result: the glue asks the module for a new string of the length (the export `il2wasm_web_string`),
  writes the chars into it, and returns it to the stub, which owns it.
- Errors: a JavaScript exception thrown by a member becomes a managed exception thrown at the call, by the module's own
  exception tag (exported as `il2wasm_exception`): `Il2Wasm.Interop.JSException(message)` when the program has that
  type, else `System.Exception(message)`. The message is the JavaScript error's `name: message`.

### 2.2 The exports the glue uses

Made only when a binding needs them: `il2wasm_web_string(length)` (a new string), `il2wasm_web_release_ref(object)`
(lets go of a reference the host held: a delegate), `il2wasm_web_error(kind, message)` (an exception to throw),
`il2wasm_web_thread()` (the current thread's id, for the handle check), `il2wasm_web_cb<n>` (calls a delegate),
`il2wasm_web_resolve<n>`, `il2wasm_web_reject` (settle a promise).

### 2.3 Callbacks

A delegate argument is retained by the stub and passed as its address. The glue makes one JavaScript function per
delegate (the same delegate passed again is the same function, so `removeEventListener` finds what
`addEventListener` was given) and keeps the delegate alive until JavaScript drops the function: a
FinalizationRegistry calls `il2wasm_web_release_ref`. A call of the function comes back through the export
`il2wasm_web_cb<n>` of the delegate type, which marshals the arguments back (a `JSHandle` argument is a new handle the
callee owns; a string is a new string, released after the call), calls the delegate, and marshals its result. An
exception that escapes the delegate is reported as an export's is (SPEC 6.2) and the function returns 0.

### 2.4 Promises

A `Task` or `Task<T>` result: the glue gives the promise an id and returns it; the stub makes a `TaskCompletionSource`
for it (`WebBinding.Track`). When the promise settles, the glue calls `il2wasm_web_resolve<n>(id, value)` (one per
result type) or `il2wasm_web_reject(id, exception)`, and the task completes there: its synchronous continuations run in
that export. A program's `await` needs the page's event loop to give control back to the browser between the call and
the settlement: that is the event loop work (branch `work/web-eventloop`: `host/run.mjs --no-block`, where a package's
JavaScript may call the module's exports from the host's loop at any time, which is what the settle exports are). This
binding only connects the promise to the task. Under `host/run.mjs` as it is on main, Main returns, the host's loop runs
the promise's callbacks, and the settled task's continuations run (WebBindingProbe's `Later`). A program that blocks on
such a task in `Main` waits forever, as a .NET program that waits for what never comes hangs.

## 3. Lifetimes

- **Handles.** A `JSHandle` is a slot in the glue's table that holds the host object. The package's wrapper classes
  (generated by the package) hold a handle and release it, through the package's `Release` member, in their `Dispose` or
  finalizer: deterministic under reference counting (SPEC 4.4: the finalizer runs at the last release). A handle from a
  member is the caller's; a handle given to a callback is the callee's.
- **Identity** (opt-in per member, `Identity = true`): the glue keeps a WeakMap from object to slot; while a slot for the
  object is held the same handle is returned again, with one more reference on the slot, so each holder releases once.
  Without it every result is a new slot.
- **Threads.** A handle belongs to the thread that made it: each thread (a worker) has its own glue and table, and the
  handle carries its thread's id (bits 24 to 30; the ids of 127 threads are told apart). Using a handle on another
  thread throws `InvalidOperationException` ("The JSHandle belongs to thread n; it was used on thread m."), as .NET's UI
  objects throw when used off their thread.
- **Cycles across the boundary** are the package's to own: a listener's delegate that captures the element it listens
  to keeps the element's wrapper alive from the host, and the host's function keeps the delegate alive until JavaScript
  drops it; neither side sees the whole cycle. The package breaks it (removing the listener releases the function; a
  wrapper's `Dispose` removes its listeners).

## 4. Decisions taken

- Attributes by name, not an encoding of the kind in the entry name.
- Promise to Task and delegate to callback are part of the compiler's binding contract.
- Identity is opt-in.
- `Release` is an eighth kind (the release import of the handle table): the package declares it like the other members,
  so a native backend can serve it too.
- `long` crosses as a Number in the JavaScript backend (WebIDL's `long long`), not a BigInt.
