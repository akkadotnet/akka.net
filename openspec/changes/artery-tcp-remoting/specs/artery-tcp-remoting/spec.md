## ADDED Requirements

### Requirement: Artery remoting is separate from classic remoting

The system SHALL provide an Artery-style remoting implementation beside the existing classic remoting implementation.

#### Scenario: Artery selected by configuration
- **WHEN** Artery remoting is enabled in configuration
- **THEN** the remote actor ref provider SHALL use `ArteryRemoting`

#### Scenario: Classic remoting preserved
- **WHEN** Artery remoting is disabled
- **THEN** classic remoting SHALL continue to operate independently

### Requirement: Artery TCP framing

Artery TCP SHALL use a connection header and length-prefixed frames.

#### Scenario: Connection header
- **WHEN** a TCP stream is opened
- **THEN** the sender SHALL write magic bytes `AKKA` followed by a 1-byte stream ID

#### Scenario: Frame header
- **WHEN** an envelope is written
- **THEN** it SHALL be preceded by a 4-byte little-endian frame length

#### Scenario: Oversized frame rejected
- **WHEN** a frame length exceeds the configured maximum frame size
- **THEN** the connection SHALL be closed with an error

### Requirement: Artery envelope uses SerializerV2 payloads

Artery envelopes SHALL carry remoting metadata separately from the `SerializerV2` payload bytes.

#### Scenario: Envelope encode
- **WHEN** a user message is sent
- **THEN** the envelope SHALL encode origin UID, serializer ID, manifest, recipient, sender, and payload bytes

#### Scenario: Envelope decode before payload deserialization
- **WHEN** an envelope is received
- **THEN** remoting metadata SHALL be decoded before payload deserialization

### Requirement: Handshake establishes UID-scoped association

Artery remoting SHALL establish remote address and UID before accepting ordinary messages.

#### Scenario: Handshake request
- **WHEN** an outbound association starts
- **THEN** it SHALL send a handshake request containing the local address and UID

#### Scenario: Handshake response
- **WHEN** an inbound node accepts a handshake
- **THEN** it SHALL reply with its local address and UID

#### Scenario: Wrong target rejected
- **WHEN** a handshake is addressed to the wrong local address
- **THEN** it SHALL be rejected or dropped with a warning

#### Scenario: UID change resets association state
- **WHEN** the same remote address appears with a new UID
- **THEN** UID-scoped state SHALL be reset

### Requirement: Control stream separated from ordinary traffic

Control traffic SHALL use a control stream that cannot be starved by ordinary user messages.

#### Scenario: Control messages routed separately
- **WHEN** handshake, liveness, quarantine, or system-message ACK/NACK messages are sent
- **THEN** they SHALL use the control stream

#### Scenario: Ordinary messages use ordinary stream
- **WHEN** user actor messages are sent
- **THEN** they SHALL use the ordinary stream unless later large-message routing applies

### Requirement: Reliable system-message delivery

System messages SHALL be delivered with explicit ACK/NACK and resend semantics independent from ordinary user traffic.

#### Scenario: System message sequenced
- **WHEN** a system message is sent
- **THEN** it SHALL be assigned a monotonically increasing sequence number for the association incarnation

#### Scenario: System message acknowledged
- **WHEN** a receiver processes a system message in order
- **THEN** it SHALL acknowledge the sequence number over the control stream

#### Scenario: Missing system message nacked
- **WHEN** a receiver observes a gap in system-message sequence numbers
- **THEN** it SHALL send a negative acknowledgement for the highest processed sequence number

#### Scenario: System message resend
- **WHEN** a system message remains unacknowledged past the resend interval
- **THEN** it SHALL be resent until acknowledged or the give-up policy triggers

#### Scenario: System message overflow quarantines
- **WHEN** the bounded system-message buffer overflows
- **THEN** the association SHALL be quarantined

### Requirement: Quarantine is one-directional and uid-scoped

Quarantine SHALL block traffic for the quarantined uid in both directions on the
quarantining system, with a deliberate outbound exemption that lets the sender
discover a restarted peer. The exemption MAY deliver a message to the quarantined
incarnation itself; the sender cannot know whether the peer restarted without
sending to it. The reply from a quarantined incarnation SHALL NOT be delivered.

#### Scenario: ActorSelection pierces outbound quarantine
- **WHEN** an `ActorSelectionMessage` is sent toward a quarantined association
- **THEN** it SHALL be transmitted to the peer address, even if the peer is still running as the quarantined uid

#### Scenario: Inbound traffic from a quarantined uid is dropped
- **WHEN** an envelope arrives whose origin uid this system has quarantined
- **THEN** the envelope SHALL be dropped before dispatch, system messages included
- **AND** a quarantine control notice SHALL be sent to the origin, unless the dropped message is itself a quarantine notice; for a heartbeat, at most one a second, and for any other message, one each time; the notice SHALL start the control stream to the origin if it has stopped

#### Scenario: New incarnation lifts quarantine
- **WHEN** a completed handshake installs a different uid for a quarantined association
- **THEN** traffic to and from the new uid SHALL flow normally
- **AND** the old uid SHALL remain quarantined

#### Scenario: Quarantined peer does not retaliate
- **WHEN** a system receives notice that a peer has quarantined it
- **THEN** it SHALL publish `ThisActorSystemQuarantinedEvent` and SHALL NOT quarantine the peer in return, because a reciprocal quarantine can split a cluster

### Requirement: Outbound queues are bounded

Artery remoting SHALL use bounded outbound queues for user and control traffic.

#### Scenario: Ordinary queue overflow deterministic
- **WHEN** the ordinary outbound queue is full
- **THEN** the message SHALL be dropped or failed according to documented policy without unbounded memory growth

#### Scenario: Control queue overflow severe
- **WHEN** the control/system outbound queue is full
- **THEN** the association SHALL fail or quarantine according to documented policy

### Requirement: Outbound streams follow Pekko's lifecycle

An outbound stream's queue SHALL survive connection retries inside a running stream and SHALL NOT survive a stream stop. Only a send SHALL start a stopped stream again.

#### Scenario: Blip inside the retry budget keeps the queue
- **WHEN** the connection of a running outbound stream fails and a retry inside the stream's budget reconnects
- **THEN** messages still queued SHALL be delivered in order

#### Scenario: Stopped stream drops its work
- **WHEN** an outbound stream stops, for example because the handshake timed out or its retry budget ran out
- **THEN** every message it queued or held SHALL be published as `Dropped`, except what was already in flight toward the connection (listed in the design) and system messages that wait for an address that never answered
- **AND** no stream SHALL run and no connection attempt SHALL be made toward that address until the next send

#### Scenario: Unacknowledged system messages quarantine on stop
- **WHEN** the control stream stops with system messages that the peer has not acknowledged and the peer's uid is known
- **THEN** those messages SHALL be published as `Dropped` and the peer's uid SHALL be quarantined

#### Scenario: Housekeeping does not reconnect
- **WHEN** the control connection fails and only heartbeats, handshake requests, acknowledgements or quarantine notices remain to send
- **THEN** the control stream SHALL retry no more than the message-stream budget and then stop

#### Scenario: Owed acknowledgement keeps control retrying
- **WHEN** the control connection fails while a system message waits in the control queue or for its acknowledgement
- **THEN** the control stream SHALL keep retrying until the message is acknowledged or `give-up-system-message-after` quarantines the peer

#### Scenario: System message to an address that never answered
- **WHEN** the control stream stops on a handshake timeout while system messages wait and no uid is known for the address
- **THEN** they SHALL wait, with no stream running, and SHALL be delivered when a handshake with the address next completes
- **AND** they SHALL be published as `Dropped` when the address is closed or quarantined or the transport shuts down
- **AND** `give-up-system-message-after` SHALL count from the moment the address first answers, not from when they started to wait

#### Scenario: A quarantined peer that only heartbeats
- **WHEN** a quarantined peer sends a heartbeat after this side's streams to it have stopped
- **THEN** a quarantine notice SHALL reach it, starting the control stream again
- **AND** while it keeps sending, or answering this side's heartbeats, one control connection SHALL serve it for as long as it lives, also when `stop-quarantined-after-idle` is shorter than `control-heartbeat-interval`

#### Scenario: Quarantined streams stop when idle
- **WHEN** nothing has arrived from a quarantined uid, answers to this side's heartbeats included, for the larger of `stop-quarantined-after-idle` and three `control-heartbeat-interval`s
- **THEN** every outbound stream to it SHALL stop, whatever this side still sends it

#### Scenario: New incarnation while a message stream runs
- **WHEN** a handshake installs a new uid for an address while an ordinary or large stream whose handshake completed against the old uid is running
- **THEN** that stream SHALL stop and publish what it queued as `Dropped`

#### Scenario: Removed cluster member never reached
- **WHEN** the cluster closes the uid of a removed member that this system never completed a handshake with
- **THEN** every outbound stream to that address SHALL stop and every queue SHALL be drained
