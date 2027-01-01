/** A node of the cluster, as `GET /api/replication/nodes` lists it. */
export interface NodeDto {
  id: number;
  /** Where its peers reach it. Empty when the node has no `LocalAddress` in its configuration. */
  address: string;
  lastSeenUtc: string;
  healthy: boolean;
  /** The node that answered. */
  local: boolean;
}
