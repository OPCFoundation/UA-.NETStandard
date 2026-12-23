; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md
; UA0001-UA0030 (1.5.378 to 2.0) ship in the 2.0 package only. New 2.0 to 2.1 rules start at UA0032.

### New Rules

Rule ID | Category  | Severity | Notes
--------|-----------|----------|------------------------------------------------------------------------------------------------------
UA0032  | Migration | Warning  | Replace the obsolete AsyncCustomNodeManager address space helpers with AsyncCustomNodeManager.AddressSpace.
UA0033  | Migration | Warning  | Move overrides of the removed activation virtuals to DefineAddressSpace / OnPredefinedNodeAdded.
UA0034  | Migration | Warning  | Replace calls of removed address space helpers that have no obsolete forwarder.
