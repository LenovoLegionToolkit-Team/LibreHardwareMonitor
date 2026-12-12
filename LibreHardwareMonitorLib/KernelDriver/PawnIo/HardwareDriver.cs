using System.Runtime.InteropServices;
using BlackSharp.Hardware.Memory.Access;

namespace LibreHardwareMonitor.KernelDriver.PawnIo;

internal sealed class HardwareDriver(AmdSmbusAuxMode auxMode) : IHardwareDriver
{
    private readonly object _memorySyncRoot = new();
    private PawnIoMemoryModuleSet _memoryModules;

    public string Name => "PawnIO";

    public bool TryOpen()
    {
        if (Software.OperatingSystem.IsUnix)
            return false;

        if (RuntimeInformation.OSArchitecture != Architecture.X64)
            return PawnIo.CanOpenDevice();

        PawnIo module = PawnIo.LoadModuleFromResource(typeof(LpcPort).Assembly, LpcPort.ModuleResourceName);

        try
        {
            return module.IsLoaded;
        }
        finally
        {
            module.Close();
        }
    }

    public IIntelMsr CreateIntelMsr() => new IntelMsr();

    public IAmdFamily0F CreateAmdFamily0F() => new AmdFamily0F();

    public IAmdFamily10 CreateAmdFamily10() => new AmdFamily10();

    public IAmdFamily17 CreateAmdFamily17() => new AmdFamily17();

    public ILpcPort CreateLpcPort() => new LpcPort();

    public ILpcAcpiEc CreateLpcAcpiEc() => new LpcAcpiEc();

    public IChromeOsEc CreateChromeOsEc() => new LpcCrOSEc();

    public IIsaBridgeEc CreateIsaBridgeEc() => new IsaBridgeEc();

    public IGigabyteIteController CreateGigabyteIteController() => null;

    public IRyzenSmu CreateRyzenSmu() => new RyzenSmu();

    public INvidiaTemperatureAccess CreateNvidia() => new Nvidia();

    public IMemoryHardwareAccess CreateMemory()
    {
        lock (_memorySyncRoot)
        {
            _memoryModules ??= new PawnIoMemoryModuleSet(auxMode);
            return new PawnIoMemoryHardware(new PawnIoMemorySMBusTransport(_memoryModules));
        }
    }

    public void Dispose()
    {
        lock (_memorySyncRoot)
        {
            _memoryModules?.Dispose();
            _memoryModules = null;
        }
    }
}
