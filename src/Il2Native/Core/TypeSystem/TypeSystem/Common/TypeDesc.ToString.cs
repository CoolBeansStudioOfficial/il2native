// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Internal.TypeSystem
{
    public partial class TypeDesc
    {
        // (a type's name never changes: formatted once (il2native: the compiler asks it of the same types again and again,
        // f449 1.6 GB of formatting garbage))
        private string _toString;

        public override string ToString()
        {
            return _toString ??= DebugNameFormatter.Instance.FormatName(this, DebugNameFormatter.FormatOptions.Default);
        }
    }
}
