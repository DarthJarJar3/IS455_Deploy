#!/usr/bin/env bash
# Export SQLite tables to CSV for manual import in Supabase Table Editor or psql \copy.
# Usage: ./scripts/export_sqlite_for_supabase.sh /path/to/shop.db /path/to/out_dir

set -euo pipefail
SQLITE_DB="${1:?path to shop.db}"
OUT_DIR="${2:?output directory for CSV files}"
mkdir -p "$OUT_DIR"

for table in customers products orders order_items order_predictions; do
  sqlite3 -header -csv "$SQLITE_DB" "SELECT * FROM $table;" >"$OUT_DIR/${table}.csv"
  echo "Wrote $OUT_DIR/${table}.csv"
done
