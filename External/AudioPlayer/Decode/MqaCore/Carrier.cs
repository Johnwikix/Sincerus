// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    internal sealed class CarrierClass
    {
        internal byte levels;
        internal Window<byte> param = new byte[3];
        internal uint word;
        internal uint recip;
    }

    private static readonly Window<CarrierClass> mqa_carrier_classes = new CarrierClass[]
    {
        new CarrierClass { levels = 1, param = new byte[] { 0x00, 0x01, 0xff }, word = 0x29, recip = 0x00000000u },
        new CarrierClass { levels = 3, param = new byte[] { 0x01, 0x05, 0xf2 }, word = 0x24, recip = 0x55555556u },
        new CarrierClass { levels = 4, param = new byte[] { 0x01, 0x04, 0xff }, word = 0x15, recip = 0x40000000u },
        new CarrierClass { levels = 8, param = new byte[] { 0x02, 0x02, 0x3f }, word = 0x29, recip = 0x20000000u },
    };

    private byte Digit(int sample, uint shift, CarrierClass cls)
    {
        uint v = (uint)(sample >> (int)shift) + 0x690000u;
        uint frac = v * cls.recip;
        return (byte)(((ulong)frac * cls.levels) >> 32);
    }

    private void CarrierDigits(Window<int> a, Window<int> b, uint count, uint shift, CarrierClass cls, Window<byte> digits)
    {
        uint i;
        shift += 8;
        for (i = 0; i < count; i++)
        {
            digits[2 * i] = Digit(a[i], shift, cls);
            digits[2 * i + 1] = Digit(b[i], shift, cls);
        }
    }
}
