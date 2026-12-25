using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;

namespace QuickLook.Next.RasterHost;

/// <summary>Lets Windows components read a file that is only known by its HANDLE, which the caller owns.</summary>
internal sealed unsafe class HandleComStream(SafeFileHandle file, long length) : IStream
{
    private readonly Lock _gate = new();
    private long _position;

    public HRESULT Read(void* pv, uint cb, uint* pcbRead)
    {
        try
        {
            lock (_gate)
            {
                int read = RandomAccess.Read(file, new Span<byte>(pv, checked((int)cb)), _position);
                _position += read;
                if (pcbRead is not null)
                    *pcbRead = (uint)read;
            }
            return HRESULT.S_OK;
        }
        catch (Exception ex)
        {
            return (HRESULT)ex.HResult;
        }
    }

    public void Seek(long dlibMove, SeekOrigin dwOrigin, ulong* plibNewPosition)
    {
        lock (_gate)
        {
            long position = checked(dlibMove + dwOrigin switch
            {
                SeekOrigin.Begin => 0,
                SeekOrigin.Current => _position,
                SeekOrigin.End => length,
                _ => throw new ArgumentOutOfRangeException(nameof(dwOrigin)),
            });
            _position = position >= 0 ? position : throw new ArgumentOutOfRangeException(nameof(dlibMove));
            if (plibNewPosition is not null)
                *plibNewPosition = (ulong)position;
        }
    }

    public void Stat(STATSTG* pstatstg, STATFLAG grfStatFlag)
        => *pstatstg = new STATSTG { type = (uint)STGTY.STGTY_STREAM, cbSize = (ulong)length, grfMode = STGM.STGM_READ };

    public HRESULT Write(void* pv, uint cb, uint* pcbWritten) => HRESULT.E_NOTIMPL;
    public void SetSize(ulong libNewSize) => throw new NotSupportedException();
    public void CopyTo(IStream pstm, ulong cb, ulong* pcbRead, ulong* pcbWritten) => throw new NotSupportedException();
    public void Commit(STGC grfCommitFlags) { }
    public void Revert() => throw new NotSupportedException();
    public void LockRegion(ulong libOffset, ulong cb, LOCKTYPE dwLockType) => throw new NotSupportedException();
    public void UnlockRegion(ulong libOffset, ulong cb, uint dwLockType) => throw new NotSupportedException();
    public void Clone(out IStream ppstm) => throw new NotSupportedException();
}
