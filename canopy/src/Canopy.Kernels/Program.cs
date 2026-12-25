using Canopy.Cuda;

// Writes the kernels that Canopy.dll carries. It is built from Canopy's own sources, so that they are written by what reads them.
using var file = File.Create(args[0]);
CudaBuilt.Write(file);
