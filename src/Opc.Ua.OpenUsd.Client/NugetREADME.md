<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Opc.Ua.OpenUsd.Client

Generic, reusable **client-side connector** for the draft OPC UA – OpenUSD Bindings companion model.

Given an OPC UA `ISession` and a pluggable `IUsdSink`, the `OpenUsdConnector`:

- discovers a server's `OpenUsdRepresentation` registry and its live / alarm / history / command bindings;
- subscribes to the sources, applies the declared conversion (`Scale`/`Offset`, engineering units, render-target semantics) and writes into the sink;
- composes component prims (§5.12–5.14) and, when the server serves them (§5.15), streams, verifies and caches the USD asset closure;
- optionally, and fail-closed, issues authorized command writes.

The stock build depends only on `Opc.Ua.Client`, so it works with a server exposing the stock OpenUSD binding,
independent of the domain model. Two `IUsdSink` implementations ship in the box: `MockUsdSink` (in-memory, for tests)
and `UsdFileSink` (authors a text `live.usda` override layer).

With the staged Binding and Cloud436 inputs, asset reads use `ClosureManifest` and `ClosureId` on an authenticated,
signed Session. The connector checks the exact logical Resource and Version in the facility's native Registry,
validates the anchored dependency inventory, and verifies each selected File's digest. It does not write to the
cache if the advertised snapshot is incomplete or changes during the read. This staged path supports hosted
relative assets, not federation proxies or session-layer closures; it never falls back to default or kind-based
selection for an advertised Assets view.

Host it with the thin `Opc.Ua.OpenUsd.Connector` command-line tool, or inject it into your own application.
