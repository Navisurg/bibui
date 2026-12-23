For bibui we provide a bit of an unorthodox system for writing the top level state system for your applications and programs.
It is built on the notion of a `Model` that defines the global state of your program. It is not global in the sense that it is a global variable, but more so that `Model` should be seen as the state model of your entire program. In essence, `Model` defines a hierarchical tree-like structure of data to define your program state. This lets any subsystem in your program traverse and view any other subsystem.

Semantically you should think of everything flowing from model through transformations into other types and caches. More on this later.

OOP codebases sometimes also try to define their object hierarchies in a tree, instead of a graph, to avoid the sometimes confusing circular object dependencies. They however often times end up with these strange, confusing, hard to read codebases and architectures, since you eventually reach a point where your object tree no longer fits the reality, and an objects needs to reference or use an object far away in the dependency tree.

`Model` completely avoids that. It is just a hierarchical system of data, where subsystems and layers can read from it, interpret the state and transform it into whatever makes sense for that subsystem.

The tree-like structure of `Model` comes from the `ModelNode` type which has intrusive links to define the tree:

```
public sealed class ModelNode : IDllClassNode<ModelNode>
{
    public NodeId Id;
    public string Value = "";
    public ModelNode? Parent, First, Last;
    public ModelNode? Next { get; set; } 
    public ModelNode? Prev { get; set; }
}
```

The Next/Prev sibling links define the sibling order of the tree.
This type is similar to an `S-expression` or the `CFG_Node` seen in raddebugger.
We will start by showing through an example how you work with `ModelNode`, and why this simple structure adds a lot of power. We will go into how such a simple structure becomes important for app persistence, and agent-driven apps.

Imagine an app that tiles windows like Hyprland, dwm, or similar, and each panel can show some relevant view of your program data. 
We may organize the `Model` tree as follows:


```
root {
    panel {
        share: 0.5
    }
    panel {
        share: 0.5
        focused
        selected
    }
}
```

Note here that the first `panel` is a node with a single child `share`. In turn `share` has a single child with value `0.5`: `share: 0.5` is how the text form writes a node with one child that has no children of its own, the same as `share { 0.5 }`. This means that `ModelNode.Value` works both as a node name or a value. You could imagine giving `ModelNode` something like `Name` and `Value` fields. That would however mean that for the `focused` and `selected` nodes, you need to either give them some boolean value or allow a "null" value. We prefer this simpler design, since it eliminates any null cases - there is always a value, but what that value means is up to interpretation for the consumers of the tree.

To build a panel UI from the above tree, you may then transform it into some typed, fast to work with `C#` types like this:

```
class Panel {
    Panel? Next
    Panel? Prev
    
    float share
}
```

Note that there is no focused or selected fields on panel. To give meaning to the tree, we can do the transformation `ModelNode` -> `Panel` by only considering which nodes have the structure of a node with value `panel` and a child `share`.

You may then imagine that the app has some reusable `ViewState` object to define cross-frame state on what is for instance focused or selected as:

```
class ViewState {
    Id Focused
    Id Selected
}
```

This is then built by considering which nodes in the tree has the `focused` and `selected` nodes. This way, we can let a separate part of the UI system use the `ViewState` to perhaps color the selected UI element a specific way.

The purpose of this example is to illustrate that the `Model` lets you define a hierarchical data system to store the global state of your application. You will not store things like a GPU resource or complex data in the `ModelNode` tree. Instead, you will write the structure of what your app has right now, and let other parts interpret this structure. As we saw with `ViewState` and `Panel`, the mapping from `ModelNode` subtree is not expected to map to types of similar shape. The transformation from `ModelNode` is expected to map into whatever shape is most convenient to your subsystem. Your subsystem may also gather information across the tree.

This was the high level intro to `Model` and how to build your app around it. In the following sections, we will go into more detail on concrete usages of `ModelNode`


# ModelNode is just a hierarchical data system
    
ModelNode is there to provide a semantic hierarchical view of the state of an application. Meaning comes from interpreting the structure of the tree, defined by its node names.

In its data representation everything is a string. This makes the tree structure easily serializable to disk, and forces you to consider what you want to write into the tree. It prevents you from accidentally writing some big layer specific resource into the tree because it is a convenient location.

The text form is described by the grammar at the top of `Parse.cs`, together with the helpers that turn a value of another type into a string and back.

Consumers of the tree must interpret and extract meaning from the structure of the tree and what each node is. We for instance saw above that the UI pass converts the `panel` nodes with a share into concrete `Panel` types, and similarly for ViewState.

Other benefits of this easily serializable to disk format is that enables you to:

1. Load a ModelNode from disk to restore an app state
2. An agent can print and get the semantic state of an app, and execute cmds
to see how the state changes.
3. You can also remote control an app by sending cmds, and reading the ModelNode tree back

We furthermore expect that an AI agent can fully interact with the app by modifying the tree nodes and sending commands. It does not have to take screenshots of the app and use the mouse.

Do note that this is on the premise that you use `Model` as we expected you to - as the global hierarchical state of your program that everything follows from.

# How you build apps with a `Model`

When you build an app, agent/human dialogue is then focused on:
1. What modelnodes should we add/use/interpret
2. Which data structures are we interpreting the modelnode into
3. Which cmds + context do we use to modify ModelNode tree and app state


# Operations on ModelNode
    
Bibui provides a few set of core operations on the generic ModelNode tree.
We should not add a bunch, since it is just a tree, so there should only
be a few simple primitives to modify the tree. Currently we have:

- reading: `FromId`, `Child`, `Children`, `ChildFor`, `ValueOf`, `ValueOfChild`
- writing: `SetValue` (sets a node's value and nothing else: the bottom of every write), `ModelNodeFromParent` (adds a node), `ReleaseModelNode` (removes a node and everything under it), `AddChildOrWrite` (writes a named value, adding it when missing)
- `PruneScratch`, once a frame

A value of another type is made a string, and read back, by small mirrored helpers: `StringFromLong` / `LongFromString`, `StringFromU32Hex` / `U32HexFromString` and so on.


# Writing back to the tree

The entire lifecycle of ModelTree can be seen in terms of a loop. Often this will be your main app/frame loop. Here you will do

1. ModelNode -> ViewState
2. ModelNode -> Context
3. ModelNode -> Domain types
4. Work on your concrete c# types
5. Write results back to ModelNode at end of frame.

There is no dirty tracking. You just "do something" each frame. For performance caching can be used such that you lookup the viewstate from the NodeId key or similar for domain types. You may also have fat per-layer state objects you use in conjunction with your ModelNode. 

Since you create each frame concrete typed C# types, and work on those, the only cost is the serialization to and from ModelNode. This is expected to be very minor compared to what else your app will do.

# App state updates in `Model`

Instead of updating the application state and `ModelNode` tree directly in the immediate mode UI pass, we provide a mechanism to centralize state updates. This is done through a command system:

```
public abstract record Cmd { }

public static void Apply(Model<Context> model, Cmd cmd, in Context ctx, Pushes<Context> push) {}
```

You subclass `Cmd` into different Cmd types. Except for UI only changes, all state updates should happen by pushing a named `Cmd` which is then handled at the next app frame in the above `Apply` function. 
This is similar to a monadic effect system together with a reader monad. Your immediate-mode pass triggers a `Cmd` to be run in some `Context` handled in `Apply` updating `Model->Model`. 

Before the loop, the app says which commands its `Apply` handles with `model.Listen`, giving it the command set's table (each command's name and arguments). At the top of each frame `model.Run()` runs every command pushed, in the order pushed: the built-in `node.*` by the model itself, every other by the `Apply` that listens to its name. Several sets may listen, each with its own `Apply`, and none of them knows the others:

```
model.Listen(AgentCmdOps.All, Agent.ApplyFor<Context>(runtime, app.Window.Events));   // bibui-agent's: model.get, ui.click, ...
model.Listen(AppCmdOps.All, App.Apply);                                               // the app's own

while (app.WaitForFrame())
{
    socket?.Pull();       // the lines a client sent, pushed as commands
    model.Run();
    socket?.Answer();     // each line's answer, back to the client
    // build, draw
}
```

With this, you may run the app headlessly, or the agent can issue commands to interact with the app: the app opens a socket (`bibui-socket`), and a client (`bibui-cli`) sends it command lines and reads the answers.

`Model` holds a stack of Context objects, and when you push a `Cmd`, the top of the Context stack gets copied, and scheduled to run with the `Cmd` in `Apply`. 

You only get a single `Context` struct, so you need to make it fat enough to hold everything you need. It is similar to one giant reader monad.

**Constraints**

Cmd can only contain strings. Any complex objects or state to run the command with must be held in the `Context`.
This again gives more power to the CLI, and the app and CLI can do the same thing - pass string args to the Cmd.

We also build the Context anew from the ModelNode tree each frame, the same way ViewState is built. That way, we can use the convention that the generic `selected` atom means the selected NodeId, and ContextFromModelNode can interpret `selected` however it needs.

This makes Cmds simple to serialize, and we don't need to rely on json.
An agent and scripted tests should easily now be able to control an entire app.

Cmds may never point into the scratch subtree, since this is derived data, and
can be evicted. However, since scratch is derived data, this should never be necessary.


# Proposed UI architecture using a Model

## Building your UI from ModelNode

## ViewState

Keep a table of `ViewState` objects, always keyed on the `NodeId` of the subtree the ViewState is defined over. Furthermore, `ViewState` is not built into bibui, but it is just a interpretation of `ModelNode` into typed C# objects. This is a safer, faster and more convenient way for UI builder code to work, and it is expected that the UI builder code goes from NodeId->ViewState object to render and work on the view. At end of frame, we can take the modified ViewState and do the `ViewState`->`ModelNode` tree update.

It is also expected that you have something like a `ViewState` object to mean the  general shared `ViewState` that many subtrees will share such as text edit state, scroll position and more reusable things that are App specific. You can then set another `object Local` field on `ViewState` to get generic state custom to your local subtree. 
`ViewState` can be text edit state from the bibui-core text layer, or scroll position or similar. These are view states that need cross-state persistence, and can be shared by many UI subtrees.

We allow that you write only to ViewState, which then later updates ModelNode, instead of always going through a Cmd. At some point, you may decide that the action is logically committed, which issues a Cmd, builds the ModelNode from ViewState and logs the action. For instance, while dragging a slider we may not need to log each slider drag, but we may update ViewState many times a second, and at the end of the frame do ViewState -> ModelNode update. At next frame we again do ModelNode -> ViewState, and on release, we "commit" the action through a Cmd and the final result of letting the slider go is logged. This sounds complicated, but this will often time be trivial given more context. For instance, changing the parameters using a slider of an expensive to run operation, might commit the action when releasing the slider triggering the Cmd:
`Operation.RunExpensiveThingAsync`. This corresponds to the "commit the action" part.

`ViewState` is touch evicted. So if you don't use some `ViewState`, make sure it gets evicted from the table of `ViewState`.

## Scratch root
    
A scratch subtree is a tree that we prune each frame, without losing any state. This means scratch is a temporary scratch tree you reflect state into. You often want UI builder code to just work on `ModelNode`, and reflecting some state into a scratch tree lets you keep this model.

To make this work nicely, you still need to make sure a scratch node gets a stable ID, so you can key things like ViewState on the NodeId of the scratch node. Similar reasoning holds on other layer derived state types.

The difference from scratch and the retained nodes, is that if a scratch node is not touched for a specific frame, it gets pruned. As a result, since we also touch evict view state, the view state bucket for the node is pruned.
A simple list of touched NodeIds in scratch is enough to be able to prune scratch end of frame.

Since scratch nodes are pruned by touch eviction, they must only store data derived state your app already holds.


## Added by Claude: thoughts not yet thought through

A todo of things the conversation touched but did not settle. Each needs a decision before it is written into the
text above.

- **The log.** `Commands` still keeps one: every command run, with its generation and context, as lines that can be
  sent again. What it is for now (replay, an agent reading what happened, undo) is not decided. Setup is written
  directly and not logged, so a replay starts from the tree setup made, or from a saved tree.
- **The generation.** Only commands count `Model.Gen`. The tree is updated mostly by commands in `Apply`; only
  UI-only changes (view state, a slider while it is held) are written inline. So `Model.Gen` is the generation of the
  app state in the tree, view state excepted: an action that ends sends one command and counts one. With no dirty
  tracking, it is open whether anything needs it beyond the log's order.
- **Selection.** Exactly one page and one panel carry `selected`, moved by `panel.focus`. A click that opens
  something sends `panel.focus` first, then the command, so each log line can be sent again on its own.
- **A derived type keeps a `NodeId`, not a `ModelNode`:** an id is the safe name across frames, on the wire and in
  the log.
- **The schema.** Deferred until a use shows its value. Expected use: descriptions and tooltips for people and
  agents, and what a command does. If it comes, it is typed C# data.
