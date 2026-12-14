// The tests share one database, and some prove tampering inside a transaction, so they run one
// at a time. There are few enough that this costs little.
[assembly: DoNotParallelize]
