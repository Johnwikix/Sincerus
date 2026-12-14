// Adapted from audioburro/mqa (MIT), see LICENSE.txt.
namespace MqaVerification.Core;

internal sealed partial class Unfold
{
    private Window<uint> crc32_table = new uint[256];

    private int ready;

    private void Build()
    {
        uint i;
        uint k;
        for (i = 0; i < 256; i++)
        {
            uint c = i;
            for (k = 0; k < 8; k++)
                c = IsSet(c & 1) ? (c >> 1) ^ 0xedb88320u : c >> 1;

            crc32_table[i] = c;
        }

        ready = 1;
    }

    private uint Crc32Word(uint crc, uint word)
    {
        uint k;
        if (!IsSet(ready))
            Build();
        for (k = 0; k < 4; k++)
            crc = crc32_table[crc & 0xff] ^ (crc >> 8);

        return crc ^ word;
    }
}
