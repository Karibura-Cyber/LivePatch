# LivePatch

Save a C# script and the new code runs immediately in the Unity Editor, with no domain reload. Live objects, statics and Play mode state are kept, and new fields appear in the Inspector.

Editor only: nothing is added to your builds.

> **Early release.** Commit your project before trying it, and see [Test status](#test-status).

## Requirements

- Unity 2021.3 to 6.7 (editors that run on Mono). Unity 7 uses CoreCLR and is not supported yet.
- Apple silicon Macs also need the Xcode Command Line Tools: `xcode-select --install`

The .NET runtime and Roslyn compiler that ship with Unity are used, so there is nothing else to install.

## Installation

1. Install [Git](https://git-scm.com/) and make sure it is on your `PATH`.
2. In Unity, open **Window > Package Manager**, press **+** and choose the option to add a package from a **Git URL**.
3. Enter:

   ```
   https://github.com/karibura-cyber/livepatch.git
   ```

   To pin a version, add its tag: `https://github.com/karibura-cyber/livepatch.git#v0.3.0`

Or add it to `Packages/manifest.json`:

```json
{
  "dependencies": {
    "com.karibura-cyber.livepatch": "https://github.com/karibura-cyber/livepatch.git#v0.3.0"
  }
}
```

If you used an earlier version called Instant Reload, close Unity and delete `Packages/com.instantreload.editor` and `Library/InstantReload` first. The two versions must not run together.

## Usage

1. Open **Tools > LivePatch > Status** and wait for `Ready`. The first launch takes longer because it builds the compile server.
2. Edit a script and save it, in Edit mode or Play mode.

Use **Tools > LivePatch > Full Reload** (Ctrl+Alt+R, or Cmd+Option+R on macOS) for a normal Unity compile and domain reload.

> **Run a Full Reload before you save or commit scenes and prefabs that use new fields.** Until then, values entered in those fields are not in the file. The reload is designed to copy them into the real fields, but the scene must have been saved once before.

## What reloads instantly

| Change | Notes |
|---|---|
| Method and property bodies, lambdas, local functions, `async`, coroutines | |
| Added, removed or renamed methods, classes, structs, enums, interfaces and files | |
| Added class fields, including initial values | Shown in the Inspector if public or `[SerializeField]` |
| `[Range]`, `[Min]`, `[Header]`, `[Tooltip]`, `[HideInInspector]` and similar | |
| `const` values | Other files that use the constant are updated too |
| Added `Update`, `LateUpdate` or `FixedUpdate` | Called in Play mode |
| New API used from another asmdef | |
| Methods and properties of generic classes, and generic methods | See [Generic code](#generic-code) |

## What needs a Full Reload

- Changing a base class or interface list, or adding an `override` or a constructor
- Adding or removing struct fields
- In a generic class: constructors, field initializers, new fields, `virtual`/`override`/interface methods, and Unity messages such as `Awake`
- A generic method, signature or constant whose change affects more than 100 files
- Changing `.asmdef`, `.asmref`, `.dll` or `.rsp` files

In Edit mode the reload runs automatically. In Play mode you get a warning, and it runs when you exit. You can turn this off in the Status window.

## Generic code

The runtime compiles a generic method separately for different types, so there is no single place to redirect. LivePatch creates a new version of the method and updates every method in your scripts that calls it.

- The more files call the method, the longer the reload takes. Above 100 files a Full Reload is used instead.
- Calls made by name (reflection, `Invoke("Name")`, `StartCoroutine("Name")`, UnityEvents set in the Inspector) keep using the old version until a Full Reload.

## Limitations

- Changing the default value of an existing field does not affect existing objects. They keep their serialized value, as usual in Unity.
- `Instantiate` does not copy values of newly added fields; the copy gets the default.
- Values of newly added fields do not support Undo.
- Event handlers that are already subscribed as lambdas, and coroutines that are already running, keep their old code until restarted.
- Static initializers are not run again, and Burst-compiled code is not replaced.
- Other newly added messages, such as `Awake` or `OnTriggerEnter`, start working after a Full Reload.
- Assemblies that use source generators reload more slowly, because the whole assembly is compiled.
- Unity's Auto Refresh is paused while the package is enabled. Assets changed in other programs are imported when you return to Unity. Before removing the package, turn off **Enabled** in the Status window, or restart Unity afterwards.

## API

Run code after a reload by adding this method to any class. It can be static; instance methods are called on every live `MonoBehaviour` or `ScriptableObject`.

```csharp
void OnScriptHotReload()
{
    RebuildCache();
}
```

From editor code:

```csharp
LivePatch.HotReload.Reloaded += types => { /* types that changed */ };

// Show newly added fields in your own custom editor:
LivePatch.HotInspector.Draw(serializedObject);
```

## Performance

Time from saving a file to the new code being live, measured on Mono 6.8 / Linux x64 with 2 CPU cores. In Unity, add the wait for the next editor update.

| Case | Time |
|---|---|
| Small project, typical edit | 20-26 ms |
| 3,000-file assembly, typical edit | 25-30 ms |
| 3,000-file assembly, first save after launch | 125-155 ms |
| Generic method called from 20 files, in a 3,000-file assembly | 0.8-1.3 s |
| Generic method called from 140 files, in a 3,000-file assembly (above the limit, for reference) | 4-5 s |
| 3,000-file assembly, changed `const` used by other files | 200-450 ms |

## How it works

1. A **compile server** runs as a separate process and survives domain reloads, so Roslyn stays warm.
2. On save, only edited files are compiled in full. Other files they depend on are reduced to declarations.
3. Old and new IL are compared, and only changed methods go into a small patch assembly that refers back to the types already loaded.
4. The patch is loaded and JIT-compiled off the main thread. A jump is then written over the start of each old method.
5. Values of new fields are stored beside each object, because an existing object cannot grow.

The server listens on `127.0.0.1` only, requires a random token, and exits with Unity.

## Test status

| Area | Status |
|---|---|
| Compiling, patching, generics, new fields, replay after a domain reload | Tested on Mono 6.8 / Linux x64 |
| Editor integration and Play mode handling | Tested against a simulated Unity API |
| Inspector drawing and copying field values during a Full Reload | Not yet verified in Unity |
| Windows, macOS, ARM64 | Not yet verified |

Reports from real projects are welcome. Please include your Unity version, operating system and the first Console error.

## Troubleshooting

- **Stuck or unexpected errors:** press **Restart server** in the Status window. If that does not help, close Unity and delete `Library/LivePatch`.
- **Turn it off temporarily:** clear **Enabled** in the Status window. Unity goes back to its normal Auto Refresh.
- **No menu:** the package did not compile. Check the first error in the Console.

## License

[MIT](LICENSE.md). Includes [Mono.Cecil](https://github.com/jbevain/cecil), also under the MIT License.
