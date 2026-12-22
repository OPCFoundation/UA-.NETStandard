<!-- SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL -->
<!-- SPDX-License-Identifier: MIT -->

# Opc.Ua.XRegistry

The abstract **xRegistry** registry base model for OPC UA: structurally identified registry
entities, an independent content-addressed document fast path, and shared abstractions a concrete registry
(for example a schema registry) builds on.

This package contains:

- the `http://opcfoundation.org/UA/xRegistry/` abstract base companion model, **compiled into
  the assembly by the OPC UA model source generator** — the ObjectTypes, their Methods and
  Variables, the generated `NodeState` classes, `*TypeClient` ObjectType proxies, and the
  `*EventTypeRecord` / `EventFilters` client surface. The input is the unpublished
  **0.7.0 draft** dated 2026-09-12, retaining the existing native event identities.
  New origin and canonical-capability declarations do not themselves advertise
  runtime support. No NodeSet2 XML is parsed
  at runtime;
- `XRegistryWellKnown` — the base companion namespace URI and the provisional NodeIds of the
  *instances* a registry materializes at runtime (the registry root, the federation proxy and
  the start of the dynamic instance range). The identifiers of the model itself come from the
  generated `ObjectTypeIds`, `MethodIds` and `VariableIds` classes;
- `IResourceContentIdProvider` — the seam that maps a resource document + format to its
  opaque content key. The key makes document bytes addressable by an Opaque NodeId but never
  replaces the entity's structural `Xid`, `ResourceId`, or `VersionId`.
- `XRegistryFederationTarget` and `IXRegistryFederationProvider` — an immutable trusted logical
  Resource binding and optional verification seam, independent of content lookup. The binding
  pins origin, application, portable NodeId and remote logical Xid; endpoint locators do not
  establish identity or trust;
- `RegistryTextFolding` — ASCII token comparison and Unicode 17 default full case
  folding for arbitrary xRegistry text. Exact lookups do not use either comparer.

It has no dependency on the OPC UA server or client SDKs; the generic client and server
pieces live in `Opc.Ua.XRegistry.Client` and `Opc.Ua.XRegistry.Server`.

## Unicode data notice

The Unicode case folding table is derived from Unicode 17.0.0
[`CaseFolding.txt`](https://www.unicode.org/Public/17.0.0/ucd/CaseFolding.txt).

```text
UNICODE LICENSE V3

COPYRIGHT AND PERMISSION NOTICE

Copyright © 1991-2026 Unicode, Inc.

NOTICE TO USER: Carefully read the following legal agreement. BY
DOWNLOADING, INSTALLING, COPYING OR OTHERWISE USING DATA FILES, AND/OR
SOFTWARE, YOU UNEQUIVOCALLY ACCEPT, AND AGREE TO BE BOUND BY, ALL OF THE
TERMS AND CONDITIONS OF THIS AGREEMENT. IF YOU DO NOT AGREE, DO NOT
DOWNLOAD, INSTALL, COPY, DISTRIBUTE OR USE THE DATA FILES OR SOFTWARE.

Permission is hereby granted, free of charge, to any person obtaining a
copy of data files and any associated documentation (the "Data Files") or
software and any associated documentation (the "Software") to deal in the
Data Files or Software without restriction, including without limitation
the rights to use, copy, modify, merge, publish, distribute, and/or sell
copies of the Data Files or Software, and to permit persons to whom the
Data Files or Software are furnished to do so, provided that either (a)
this copyright and permission notice appear with all copies of the Data
Files or Software, or (b) this copyright and permission notice appear in
associated Documentation.

THE DATA FILES AND SOFTWARE ARE PROVIDED "AS IS", WITHOUT WARRANTY OF ANY
KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT OF
THIRD PARTY RIGHTS.

IN NO EVENT SHALL THE COPYRIGHT HOLDER OR HOLDERS INCLUDED IN THIS NOTICE
BE LIABLE FOR ANY CLAIM, OR ANY SPECIAL INDIRECT OR CONSEQUENTIAL DAMAGES,
OR ANY DAMAGES WHATSOEVER RESULTING FROM LOSS OF USE, DATA OR PROFITS,
WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION,
ARISING OUT OF OR IN CONNECTION WITH THE USE OR PERFORMANCE OF THE DATA
FILES OR SOFTWARE.

Except as contained in this notice, the name of a copyright holder shall
not be used in advertising or otherwise to promote the sale, use or other
dealings in these Data Files or Software without prior written
authorization of the copyright holder.
```
