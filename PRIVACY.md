# Privacy

ParquetPrune processes only the two streams and selection supplied by the caller. It creates no temporary files, opens no external paths or network connections, and emits no telemetry, queues or logs. The host decides where the streams read and write, and controls retention. Controlled file errors contain fixed messages. Exceptions from streams remain under the caller's control.
