---
name: Plugin idea
about: Suggest a new plugin for GhostDeck
title: "[Plugin] "
labels: plugin, enhancement
---

<!--
Thanks for suggesting a plugin!

Before opening, please check that the idea isn't already covered by the built-in
Commands or Telemetry plugins, or by an existing issue.

A GhostDeck plugin is a C# class implementing IDeckPlugin. See the guide:
plugins-src/GhostDeck.Plugin.Template/README.md
-->

**Plugin name**

A short name for the plugin.

**What it does**

What the plugin does and what problem it solves.

**Action kind(s)**

Which action kind(s) the plugin would register (e.g. `myplugin`), and an example
target for each. A route in the Settings UI whose `kind` matches is dispatched to
the plugin's `ExecuteAsync`.

**Deck state (optional)**

Does the plugin push values to the deck via `PublishState`? List the keys and
what they represent. (The deck only shows keys bound as a tile `stateKey`.)

**Sensors (optional)**

Does it contribute entries to the sensor catalog (`ISensorSource`)?

**Anything else**

Links, references, or a reference implementation if you have one.