// 先拿好一個 nonce 放著，按下登入時馬上就有得用（彈出視窗要在使用者點擊後盡快打開，瀏覽器才不會擋）。
// 每個 nonce 只能用一次：take() 交出一個，同時在背景先拿下一個。
// 先拿的那次失敗、或放太久，就當場重拿，不會一直卡在同一個失敗的結果上
export interface NonceSupply { take: () => Promise<string> }

export function createNonceSupply({ fetchNonce, maxAgeMs, now = Date.now }: {
  fetchNonce: () => Promise<string>
  maxAgeMs: number
  now?: () => number
}): NonceSupply {
  const prefetch = () => {
    const pending = fetchNonce().then((nonce) => ({ nonce, fetchedAt: now() }))
    // 失敗的話等 take() await 它時才處理；先掛一個空的 catch，只是讓瀏覽器不要報「未處理的 Promise 錯誤」
    pending.catch(() => undefined)
    return pending
  }
  let next = prefetch()

  return {
    async take() {
      const prefetched = next
      next = prefetch()
      const ready = await prefetched.catch(() => null)
      if (ready && now() - ready.fetchedAt <= maxAgeMs) return ready.nonce
      return fetchNonce()
    },
  }
}
