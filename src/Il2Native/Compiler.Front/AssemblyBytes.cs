namespace Il2Native.Compiler.Resident;

// A gather is confined to the current lane's byte slice. An absent or truncated
// word yields zero. Consumers that admit zero as data must check bounds separately.
internal interface IByteSlice<T>
{
    T Length { get; }
    T Read8(T offset);
    T IndexOfZero(T start, T length);
    T Gather32(T start, T index, T stride);
}
