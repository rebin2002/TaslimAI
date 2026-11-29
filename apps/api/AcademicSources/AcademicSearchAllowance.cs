namespace Taslim.Api.AcademicSources;

/// <summary>Shared by the calls in one discovery attempt. A slot is consumed before the network send, including on retry.</summary>
public sealed class AcademicSearchAllowance(int maximum, AcademicSearchAllowance? shared = null)
{
    private int used;
    public int Used => Volatile.Read(ref used);
    public int Remaining => maximum - Used;

    public void Take()
    {
        int count;
        do
        {
            count = Used;
            if (count >= maximum)
                throw new AcademicSourceUnavailableException(new AcademicProviderErrorDetails(null, "search_call_limit"));
        } while (Interlocked.CompareExchange(ref used, count + 1, count) != count);
        try
        {
            shared?.Take();
        }
        catch (AcademicSourceUnavailableException)
        {
            Interlocked.Decrement(ref used);
            throw;
        }
    }
}
