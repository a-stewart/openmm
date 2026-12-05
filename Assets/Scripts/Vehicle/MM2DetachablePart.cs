using System.Collections;
using UnityEngine;
using MM2.Archive;

namespace MM2.Vehicle
{
    /// <summary>
    /// Represents a breakable vehicle sub-part (bumper, fender, spoiler, mirror, lightbar)
    /// built under `DetachableParts`. On heavy localized impacts or vehicle totaling, hides
    /// the attached mesh and launches a tumbling physics debris clone so repairs can cleanly
    /// reattach the part without leaking scene objects.
    /// </summary>
    public sealed class MM2DetachablePart : MonoBehaviour
    {
        public string ChunkName;
        public int ZoneMask = MM2RuntimePaintjobBinder.DamageZoneTopOrGeneral;
        public float BreakDamageThreshold01 = 0.35f;
        public bool IsDetached { get; private set; }

        private GameObject activeDebrisClone;

        /// <summary>
        /// Infers the vehicle damage zone mask from chunk naming conventions (`BREAK01_H` front,
        /// `BREAK23_H` rear, `BREAK03_H`/`BREAK12_H` sides, `SRN*` roof) and Unity local bounds center.
        /// </summary>
        public static int InferZoneMask(string chunkName, Vector3 localCenterUnity)
        {
            string upper = (chunkName ?? "").ToUpperInvariant();
            if (upper.StartsWith("SRN"))
            {
                return MM2RuntimePaintjobBinder.DamageZoneTopOrGeneral;
            }
            if (upper.StartsWith("BREAK01"))
            {
                return MM2RuntimePaintjobBinder.DamageZoneFront;
            }
            if (upper.StartsWith("BREAK23"))
            {
                return MM2RuntimePaintjobBinder.DamageZoneRear;
            }
            if (upper.StartsWith("BREAK03") || upper.StartsWith("BREAK12"))
            {
                return MM2RuntimePaintjobBinder.DamageZoneSide;
            }

            int mask = 0;
            if (localCenterUnity.z > 0.35f) mask |= MM2RuntimePaintjobBinder.DamageZoneFront;
            else if (localCenterUnity.z < -0.35f) mask |= MM2RuntimePaintjobBinder.DamageZoneRear;

            if (Mathf.Abs(localCenterUnity.x) > 0.38f) mask |= MM2RuntimePaintjobBinder.DamageZoneSide;
            if (localCenterUnity.y > 0.95f || mask == 0) mask |= MM2RuntimePaintjobBinder.DamageZoneTopOrGeneral;
            return mask;
        }

        public void Detach(
            Vector3 carVelocity,
            Vector3 hitWorldPoint,
            Vector3 hitWorldNormal,
            float severity01,
            Collider[] vehicleColliders)
        {
            if (IsDetached) return;

            MeshFilter mf = GetComponent<MeshFilter>();
            MeshRenderer mr = GetComponent<MeshRenderer>();
            if (mf == null || mf.sharedMesh == null || mr == null)
            {
                IsDetached = true;
                gameObject.SetActive(false);
                return;
            }

            IsDetached = true;

            GameObject debris = new GameObject($"{transform.root.name}_{ChunkName}_Debris");
            debris.transform.SetPositionAndRotation(transform.position, transform.rotation);
            debris.transform.localScale = transform.lossyScale;

            MeshFilter dmf = debris.AddComponent<MeshFilter>();
            dmf.sharedMesh = mf.sharedMesh;

            MeshRenderer dmr = debris.AddComponent<MeshRenderer>();
            dmr.sharedMaterials = mr.sharedMaterials;

            Bounds b = mf.sharedMesh.bounds;
            BoxCollider box = debris.AddComponent<BoxCollider>();
            box.center = b.center;
            box.size = new Vector3(
                Mathf.Max(0.14f, b.size.x),
                Mathf.Max(0.10f, b.size.y),
                Mathf.Max(0.14f, b.size.z));

            if (vehicleColliders != null)
            {
                for (int i = 0; i < vehicleColliders.Length; i++)
                {
                    if (vehicleColliders[i] != null && vehicleColliders[i].enabled)
                    {
                        Physics.IgnoreCollision(box, vehicleColliders[i], true);
                    }
                }
            }

            Rigidbody drb = debris.AddComponent<Rigidbody>();
            drb.mass = 16f;
            drb.linearDamping = 0.25f;
            drb.angularDamping = 0.2f;
            drb.interpolation = RigidbodyInterpolation.Interpolate;

            Vector3 awayFromImpact = (transform.position - hitWorldPoint);
            if (awayFromImpact.sqrMagnitude < 0.01f)
            {
                awayFromImpact = hitWorldNormal.sqrMagnitude > 0.01f ? hitWorldNormal : Vector3.up;
            }
            else
            {
                awayFromImpact.Normalize();
            }

            float popSpeed = Mathf.Lerp(3.5f, 9.5f, Mathf.Clamp01(severity01));
            Vector3 scatter = Random.insideUnitSphere * 2.2f;
            drb.linearVelocity = carVelocity * 0.78f
                               + awayFromImpact * popSpeed
                               + Vector3.up * Random.Range(2.4f, 6.0f)
                               + scatter;
            drb.angularVelocity = Random.insideUnitSphere * Random.Range(7f, 16f);

            activeDebrisClone = debris;
            Destroy(debris, 14f);

            gameObject.SetActive(false);
        }

        public void Reattach()
        {
            if (activeDebrisClone != null)
            {
                Destroy(activeDebrisClone);
                activeDebrisClone = null;
            }

            IsDetached = false;
            if (!gameObject.activeSelf)
            {
                gameObject.SetActive(true);
            }
        }

        private void OnDestroy()
        {
            if (activeDebrisClone != null)
            {
                Destroy(activeDebrisClone);
                activeDebrisClone = null;
            }
        }
    }
}
