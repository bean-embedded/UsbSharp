// Windows x64 diagnostic helper, loaded only for the window boundary snapshots.
#include <windows.h>
#include <pdh.h>
#include <stdint.h>
#include <stdlib.h>
#include <wchar.h>

// Thread performance counters expose the cumulative raw count and the OS thread ID.
__declspec(dllexport) int64_t switches(void)
{
    PDH_HQUERY q = NULL;
    PDH_HCOUNTER ids, counts;
    PPDH_RAW_COUNTER_ITEM_W a = NULL, b = NULL;
    DWORD as = 0, bs = 0, an = 0, bn = 0;
    int64_t result = -1;
    if (PdhOpenQueryW(NULL, 0, &q) ||
        PdhAddEnglishCounterW(q, L"\\Thread(*)\\ID Thread", 0, &ids) ||
        PdhAddEnglishCounterW(q, L"\\Thread(*)\\Context Switches/sec", 0, &counts) ||
        PdhCollectQueryData(q)) goto done;
    PdhGetRawCounterArrayW(ids, &as, &an, NULL);
    PdhGetRawCounterArrayW(counts, &bs, &bn, NULL);
    a = malloc(as); b = malloc(bs);
    if (!a || !b || PdhGetRawCounterArrayW(ids, &as, &an, a) || PdhGetRawCounterArrayW(counts, &bs, &bn, b)) goto done;
    for (DWORD i = 0; i < an; i++) {
        if (a[i].RawValue.FirstValue != GetCurrentThreadId()) continue;
        for (DWORD j = 0; j < bn; j++) {
            if (wcscmp(a[i].szName, b[j].szName) == 0 && b[j].RawValue.CStatus <= 1) {
                result = b[j].RawValue.FirstValue; break;
            }
        }
        break;
    }
done:
    free(a); free(b); if (q) PdhCloseQuery(q);
    return result;
}
