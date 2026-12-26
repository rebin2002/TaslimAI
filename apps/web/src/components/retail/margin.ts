export function remainingMargin(
  price: number,
  credits: number,
  costPerThousand: number,
  percent: number,
  fixed: number,
  referral: number,
) {
  if (
    ![price, credits, costPerThousand, percent, fixed, referral].every(
      (n) => Number.isFinite(n) && n >= 0,
    ) ||
    !price ||
    percent > 100 ||
    referral > 100
  )
    return null;
  const ai = (credits * costPerThousand) / 1000,
    fee = (price * percent) / 100 + fixed;
  const margin = ((price - ai - fee) * 100) / price;
  if (!Number.isFinite(margin)) return null;
  return {
    ai,
    fee,
    margin,
    after: margin - referral,
    headroom: Math.max(0, margin - 60),
  };
}
