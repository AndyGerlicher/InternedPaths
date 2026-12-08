using System.Runtime.CompilerServices;

// Every stackalloc in this library is fully written before it is read.
[module: SkipLocalsInit]
