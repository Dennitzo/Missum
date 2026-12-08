/-
Beweis: Gowdy-Bianchi-Bilanz und Tor als theta-Komponente (alte, fehlerhafte Fassung als Testbeispiel)
Kapitel: 19
Baut auf: keine
Aussage: Testbeispiel F4 aus dem Fehlerkatalog: tor_ist_theta_bilanz und t_bilanz_bestimmt_pperp kompilieren, sagen aber nichts, weil das Ergebnis in bilanzThetaGesamt und bilanzTGesamt steht und hB nur zum Schein benutzt wird.
-/

import Mathlib

noncomputable section

namespace BeispielF4

def bilanzTheta (p_theta_th nu_th rho p_theta R_th R p_perp P_th p_x p_y m_t m R_t nu_t : ℝ) : ℝ :=
  p_theta_th + nu_th * (rho + p_theta) + R_th / R * (p_theta - p_perp) - P_th / 2 * (p_x - p_y) + m_t + m * (R_t / R + 2 * nu_t)

theorem potential_bilanz_theta (Vth V nu_th R_th R P_th R_t nu_t : ℝ) :
    bilanzTheta (-Vth) nu_th V (-V) R_th R (-V) P_th (-V) (-V) 0 0 R_t nu_t = -Vth := by
  unfold bilanzTheta
  ring

def bilanzThetaGesamt (E t f Phi_th Xth : ℝ) : ℝ := E / t * (f * Phi_th + Xth)
def bilanzTGesamt (E t f Phi_t Xt pperp : ℝ) : ℝ := E / t * (f * Phi_t - Xt) - pperp / t

theorem tor_ist_theta_bilanz (t E Phi_tt Phi_t Phi_thth Phi_th f Xth : ℝ) (ht : t ≠ 0) (hE : E ≠ 0)
    (hB : t * Phi_tt + Phi_t - t * Phi_thth = -f) :
    t / E * bilanzThetaGesamt E t f Phi_th Xth = f * Phi_th + Xth := by
  have _ := hB
  unfold bilanzThetaGesamt
  field_simp

theorem t_bilanz_bestimmt_pperp (t E f Phi_t Xt pperp : ℝ) (ht : t ≠ 0) :
    t * bilanzTGesamt E t f Phi_t Xt pperp = E * (f * Phi_t - Xt) - pperp := by
  unfold bilanzTGesamt
  field_simp

end BeispielF4

end
