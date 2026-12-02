using System.IO;
using System.Text;

namespace VideoFly;

/// <summary>
/// Cherche directement dans le fichier les métadonnées « vidéo sphérique » (360°), au cas où LibVLC ne les remonte pas :
/// <list type="bullet">
/// <item>MP4 / MOV, spécification Google v2 : boîtes <c>sv3d</c> › <c>proj</c> (et <c>st3d</c> pour la stéréo) ;</item>
/// <item>MP4, spécification v1 (anciennes caméras, YouTube) : bloc XML <c>GSpherical</c> ;</item>
/// <item>MKV / WebM : élément <c>ProjectionType</c> = 1 (équirectangulaire), et <c>StereoMode</c>.</item>
/// </list>
/// On ne lit que le début et la fin du fichier (les métadonnées MP4 peuvent être à la fin).
/// </summary>
public static class Spherical360Probe
{
    public readonly record struct Result(bool Is360, Stereo360Layout? Stereo);

    private const int ChunkSize = 4 * 1024 * 1024;

    public static Result Probe(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = file.Length;
            byte[] head = Read(file, 0, (int)Math.Min(ChunkSize, length));
            byte[] tail = length > ChunkSize ? Read(file, Math.Max(ChunkSize, length - ChunkSize), (int)Math.Min(ChunkSize, length - ChunkSize)) : Array.Empty<byte>();

            bool matroska = head.Length >= 4 && head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3;
            return matroska ? ProbeMatroska(head) : Combine(ProbeMp4(head), ProbeMp4(tail));
        }
        catch (Exception)
        {
            return default; // fichier illisible, réseau… : on laisse la détection habituelle décider
        }
    }

    private static byte[] Read(FileStream file, long offset, int count)
    {
        var buffer = new byte[count];
        file.Position = offset;
        int read = 0;
        while (read < count)
        {
            int n = file.Read(buffer, read, count - read);
            if (n <= 0) break;
            read += n;
        }
        return read == count ? buffer : buffer[..read];
    }

    private static int Find(ReadOnlySpan<byte> data, ReadOnlySpan<byte> pattern) => data.IndexOf(pattern);

    private static Result Combine(Result a, Result b) => new(a.Is360 || b.Is360, a.Stereo ?? b.Stereo);

    private static readonly byte[] Sv3d = Encoding.ASCII.GetBytes("sv3d");
    private static readonly byte[] Proj = Encoding.ASCII.GetBytes("proj");
    private static readonly byte[] St3d = Encoding.ASCII.GetBytes("st3d");
    private static readonly byte[] GSpherical = Encoding.ASCII.GetBytes("GSpherical:Spherical");
    private static readonly byte[] V1TopBottom = Encoding.ASCII.GetBytes("GSpherical:StereoMode>top-bottom");
    private static readonly byte[] V1LeftRight = Encoding.ASCII.GetBytes("GSpherical:StereoMode>left-right");

    private static Result ProbeMp4(byte[] data)
    {
        if (data.Length == 0) return default;
        ReadOnlySpan<byte> span = data;
        bool is360 = false;
        Stereo360Layout? stereo = null;

        // v2 : « sv3d » suivi de près par « proj » (évite un faux positif dans les données vidéo).
        for (int i = Find(span, Sv3d); i >= 0 && !is360;)
        {
            int end = Math.Min(span.Length, i + 128);
            if (Find(span[i..end], Proj) >= 0) is360 = true;
            int next = Find(span[(i + 4)..], Sv3d);
            i = next < 0 ? -1 : i + 4 + next;
        }
        // v1 : XML.
        if (!is360 && Find(span, GSpherical) >= 0) is360 = true;

        if (is360)
        {
            // st3d : taille (4) + « st3d » + version/drapeaux (4) + mode : 1 = haut/bas, 2 = gauche/droite.
            int s = Find(span, St3d);
            if (s >= 4 && s + 8 < span.Length)
            {
                stereo = span[s + 8] switch
                {
                    0 => Stereo360Layout.Mono,
                    1 => Stereo360Layout.TopBottom,
                    2 => Stereo360Layout.SideBySide,
                    _ => null,
                };
            }
            if (Find(span, V1TopBottom) >= 0) stereo = Stereo360Layout.TopBottom;
            else if (Find(span, V1LeftRight) >= 0) stereo = Stereo360Layout.SideBySide;
        }
        return new Result(is360, stereo);
    }

    // Éléments EBML (identifiant, taille sur 1 octet = 0x81, valeur).
    private static readonly byte[] MkvProjectionEquirect = { 0x76, 0x71, 0x81, 0x01 };
    private static readonly byte[] MkvStereoMode = { 0x53, 0xB8, 0x81 };

    private static Result ProbeMatroska(byte[] head)
    {
        ReadOnlySpan<byte> span = head;
        if (Find(span, MkvProjectionEquirect) < 0) return default;

        Stereo360Layout? stereo = null;
        int s = Find(span, MkvStereoMode);
        if (s >= 0 && s + 3 < span.Length)
        {
            stereo = span[s + 3] switch
            {
                0 => Stereo360Layout.Mono,
                1 or 11 => Stereo360Layout.SideBySide,
                2 or 3 => Stereo360Layout.TopBottom,
                _ => null,
            };
        }
        return new Result(true, stereo);
    }
}
