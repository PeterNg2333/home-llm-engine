const USD_TO_HKD = 7.8;
const hkd = usd => {
  if (usd == null || !Number.isFinite(usd)) return '–';
  const value = usd * USD_TO_HKD, magnitude = Math.abs(value);
  if (value === 0 || magnitude >= 1) return 'HK$' + value.toLocaleString('en-HK', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  if (magnitude < 0.000001) return '<HK$0.000001';
  return 'HK$' + value.toFixed(magnitude >= 0.01 ? 4 : 6).replace(/(\.\d\d\d*?)0+$/, '$1');
};
