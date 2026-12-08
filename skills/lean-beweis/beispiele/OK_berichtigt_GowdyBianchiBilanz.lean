/-
Beweis: Gowdy-Bianchi-Bilanz und Tor als theta-Komponente
Kapitel: 19
Baut auf: Funktional/Gowdy/GowdyIntegrabilitaet
Aussage: Die Bilanzformeln B1 sind Definitionen (ihre Herleitung aus der Metrik pruefen phase30 und phase46); der Potentialfall erfuellt sie; fuer das Skalarfeld in konformer Flaechenzeit mit E = e^(-2 nu), Et = -2 nu_t E, Eth = -2 nu_th E sind sie BoxPhi*Phi_t und BoxPhi*Phi_theta; fuer Skalarfeld plus Quantenspannung mit rho_Q = p_theta^Q = E*X/t, m_Q = 0 und transversalem Druck pQ gilt unter der Bohmschen Gleichung t*Phi_tt + Phi_t - t*Phi_thth = -f, dass t/E mal die theta-Bilanz gleich f*Phi_theta + X_theta und t mal die t-Bilanz gleich E*(f*Phi_t - X_t) - pQ ist; bei R ungleich 0 und R_t ungleich 0 fuehrt die Elimination von p_perp aus der t-Bilanz auf p_theta_theta + alpha*p_theta - beta.
-/

import Mathlib

noncomputable section

namespace GowdyBianchiBilanz

def bilanzT (rho_t nu_t rho p_theta R_t R p_perp P_t p_x p_y m_th m R_th nu_th : ℝ) : ℝ :=
  -rho_t - nu_t * (rho + p_theta) - R_t / R * (rho + p_perp) - P_t / 2 * (p_x - p_y) - m_th - m * (R_th / R + 2 * nu_th)

def bilanzTheta (p_theta_th nu_th rho p_theta R_th R p_perp P_th p_x p_y m_t m R_t nu_t : ℝ) : ℝ :=
  p_theta_th + nu_th * (rho + p_theta) + R_th / R * (p_theta - p_perp) - P_th / 2 * (p_x - p_y) + m_t + m * (R_t / R + 2 * nu_t)

theorem potential_bilanz (Vt Vth : ℝ) (V : ℝ) (nu_t nu_th R_t R_th R P_t P_th : ℝ) :
    bilanzT Vt nu_t V (-V) R_t R (-V) P_t (-V) (-V) 0 0 R_th nu_th = -Vt
    ∧ bilanzTheta (-Vth) nu_th V (-V) R_th R (-V) P_th (-V) (-V) 0 0 R_t nu_t = -Vth := by
  unfold bilanzT bilanzTheta
  constructor
  · ring
  · ring

def rhoPhi (E Phi_t Phi_th : ℝ) : ℝ := E * (Phi_t ^ 2 + Phi_th ^ 2) / 2
def pThetaPhi (E Phi_t Phi_th : ℝ) : ℝ := E * (Phi_t ^ 2 + Phi_th ^ 2) / 2
def mPhi (E Phi_t Phi_th : ℝ) : ℝ := -E * Phi_t * Phi_th
def pPerpPhi (E Phi_t Phi_th : ℝ) : ℝ := E * (Phi_t ^ 2 - Phi_th ^ 2) / 2
def rhoPhi_t (E Et Phi_t Phi_tt Phi_th Phi_tth : ℝ) : ℝ :=
  Et * (Phi_t ^ 2 + Phi_th ^ 2) / 2 + E * (Phi_t * Phi_tt + Phi_th * Phi_tth)
def pThetaPhi_th (E Eth Phi_t Phi_tth Phi_th Phi_thth : ℝ) : ℝ :=
  Eth * (Phi_t ^ 2 + Phi_th ^ 2) / 2 + E * (Phi_t * Phi_tth + Phi_th * Phi_thth)
def mPhi_t (E Et Phi_t Phi_tt Phi_th Phi_tth : ℝ) : ℝ :=
  -(Et * Phi_t * Phi_th + E * Phi_tt * Phi_th + E * Phi_t * Phi_tth)
def mPhi_th (E Eth Phi_t Phi_tth Phi_th Phi_thth : ℝ) : ℝ :=
  -(Eth * Phi_t * Phi_th + E * Phi_tth * Phi_th + E * Phi_t * Phi_thth)
def boxPhi (E t Phi_tt Phi_t Phi_thth : ℝ) : ℝ :=
  E / t * (-(t * Phi_tt + Phi_t) + t * Phi_thth)

theorem skalar_bilanz_flaechenzeit (t E Et Eth Phi_t Phi_tt Phi_th Phi_tth Phi_thth nu_t nu_th : ℝ)
    (ht : t ≠ 0) (hE : E ≠ 0) (hEt : Et = -2 * nu_t * E) (hEth : Eth = -2 * nu_th * E) :
    bilanzT (rhoPhi_t E Et Phi_t Phi_tt Phi_th Phi_tth) nu_t (rhoPhi E Phi_t Phi_th) (pThetaPhi E Phi_t Phi_th) 1 t (pPerpPhi E Phi_t Phi_th) 0 (pPerpPhi E Phi_t Phi_th) (pPerpPhi E Phi_t Phi_th) (mPhi_th E Eth Phi_t Phi_tth Phi_th Phi_thth) (mPhi E Phi_t Phi_th) 0 nu_th = boxPhi E t Phi_tt Phi_t Phi_thth * Phi_t
    ∧ bilanzTheta (pThetaPhi_th E Eth Phi_t Phi_tth Phi_th Phi_thth) nu_th (rhoPhi E Phi_t Phi_th) (pThetaPhi E Phi_t Phi_th) 0 t (pPerpPhi E Phi_t Phi_th) 0 (pPerpPhi E Phi_t Phi_th) (pPerpPhi E Phi_t Phi_th) (mPhi_t E Et Phi_t Phi_tt Phi_th Phi_tth) (mPhi E Phi_t Phi_th) 1 nu_t = boxPhi E t Phi_tt Phi_t Phi_thth * Phi_th := by
  unfold bilanzT bilanzTheta rhoPhi pThetaPhi mPhi pPerpPhi rhoPhi_t pThetaPhi_th mPhi_t mPhi_th boxPhi
  rw [hEt, hEth]
  constructor
  · field_simp
    ring
  · field_simp
    ring

/-- Theta-Bilanz von Skalarfeld plus Quantenspannung (rho_Q = p_theta^Q = E*X/t, m_Q = 0,
transversaler Druck pQ) in konformer Flaechenzeit: unter der Bohmschen Gleichung ist sie
E/t mal (f*Phi_theta + X_theta). -/
theorem tor_ist_theta_bilanz (t E Et Eth Phi_t Phi_tt Phi_th Phi_tth Phi_thth nu_t nu_th f X Xth pQ : ℝ)
    (ht : t ≠ 0) (hE : E ≠ 0) (hEt : Et = -2 * nu_t * E) (hEth : Eth = -2 * nu_th * E)
    (hB : t * Phi_tt + Phi_t - t * Phi_thth = -f) :
    t / E * bilanzTheta
        (pThetaPhi_th E Eth Phi_t Phi_tth Phi_th Phi_thth + (Eth * X + E * Xth) / t) nu_th
        (rhoPhi E Phi_t Phi_th + E * X / t) (pThetaPhi E Phi_t Phi_th + E * X / t) 0 t
        (pPerpPhi E Phi_t Phi_th + pQ) 0 (pPerpPhi E Phi_t Phi_th + pQ) (pPerpPhi E Phi_t Phi_th + pQ)
        (mPhi_t E Et Phi_t Phi_tt Phi_th Phi_tth) (mPhi E Phi_t Phi_th) 1 nu_t
      = f * Phi_th + Xth := by
  have hf : f = -(t * Phi_tt + Phi_t - t * Phi_thth) := by linarith
  subst hf
  unfold bilanzTheta rhoPhi pThetaPhi mPhi pPerpPhi pThetaPhi_th mPhi_t
  rw [hEt, hEth]
  field_simp
  ring

/-- t-Bilanz von Skalarfeld plus Quantenspannung: unter der Bohmschen Gleichung ist t mal die
t-Bilanz gleich E*(f*Phi_t - X_t) - pQ; sie legt also nur den transversalen Druck pQ fest. -/
theorem t_bilanz_bestimmt_pperp (t E Et Eth Phi_t Phi_tt Phi_th Phi_tth Phi_thth nu_t nu_th f X Xt pQ : ℝ)
    (ht : t ≠ 0) (hEt : Et = -2 * nu_t * E) (hEth : Eth = -2 * nu_th * E)
    (hB : t * Phi_tt + Phi_t - t * Phi_thth = -f) :
    t * bilanzT
        (rhoPhi_t E Et Phi_t Phi_tt Phi_th Phi_tth + (Et * X + E * Xt) / t - E * X / t ^ 2) nu_t
        (rhoPhi E Phi_t Phi_th + E * X / t) (pThetaPhi E Phi_t Phi_th + E * X / t) 1 t
        (pPerpPhi E Phi_t Phi_th + pQ) 0 (pPerpPhi E Phi_t Phi_th + pQ) (pPerpPhi E Phi_t Phi_th + pQ)
        (mPhi_th E Eth Phi_t Phi_tth Phi_th Phi_thth) (mPhi E Phi_t Phi_th) 0 nu_th
      = E * (f * Phi_t - Xt) - pQ := by
  have hf : f = -(t * Phi_tt + Phi_t - t * Phi_thth) := by linarith
  subst hf
  unfold bilanzT rhoPhi pThetaPhi mPhi pPerpPhi rhoPhi_t mPhi_th
  rw [hEt, hEth]
  field_simp
  ring

theorem elimination_konform (R Rt Rth nu_t nu_th P_t P_th rho rho_t p_theta p_theta_th p_x p_y m m_t m_th : ℝ)
    (hR : R ≠ 0) (hRt : Rt ≠ 0) :
    let pperp := -rho - R / Rt * (rho_t + nu_t * (rho + p_theta) + P_t / 2 * (p_x - p_y) + m_th + m * (Rth / R + 2 * nu_th))
    let alpha := nu_th + Rth / R + nu_t * Rth / Rt
    let beta := -alpha * rho - Rth / Rt * (rho_t + P_t / 2 * (p_x - p_y) + m_th + m * (Rth / R + 2 * nu_th)) + P_th / 2 * (p_x - p_y) - m_t - m * (Rt / R + 2 * nu_t)
    bilanzTheta p_theta_th nu_th rho p_theta Rth R pperp P_th p_x p_y m_t m Rt nu_t = p_theta_th + alpha * p_theta - beta := by
  simp only
  unfold bilanzTheta
  field_simp
  ring

end GowdyBianchiBilanz

end
