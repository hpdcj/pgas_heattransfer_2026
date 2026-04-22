using SlurmClusterManager
using Distributed
using Plots
ENV["GKSwstype"] = "nul"

manager = SlurmManager(launch_timeout=120)
addprocs(manager)

# ── helpers (kontroler) ────────────────────────────────────────────────────────

function find_best_grid(n)
    square_side = floor(Int, sqrt(n))
    for px in square_side:-1:1
        n % px == 0 && return px, div(n, px)
    end
    return 1, n
end

function build_radiator_mask(nx, ny; center_x=cld(nx,2), center_y=cld(ny,2))
    mask = falses(nx, ny)
    min_size = min(nx, ny)
    base_half_width     = max(8, min(nx ÷ 3, min_size ÷ 3))
    base_half_thickness = max(1, min_size ÷ 45)
    fin_height          = max(8, min_size ÷ 4)
    fin_half_thickness  = 1
    fin_count           = min_size >= 80 ? 7 : 5
    fin_spacing         = max(3, (2 * base_half_width) ÷ max(1, fin_count - 1))

    src_x = clamp(center_x - fin_height ÷ 2, 1 + base_half_thickness, nx - base_half_thickness)
    src_y = clamp(center_y, 1 + base_half_width, ny - base_half_width)

    base_xs = max(1, src_x - base_half_thickness)
    base_xe = min(nx, src_x + base_half_thickness)
    base_ys = max(1, src_y - base_half_width)
    base_ye = min(ny, src_y + base_half_width)
    mask[base_xs:base_xe, base_ys:base_ye] .= true

    base_top_x  = src_x + base_half_thickness
    fin_top_x   = min(nx, base_top_x + fin_height)
    first_fin_y = src_y - ((fin_count - 1) * fin_spacing) ÷ 2

    for i in 0:fin_count-1
        fin_y  = first_fin_y + i * fin_spacing
        fin_ys = max(1, fin_y - fin_half_thickness)
        fin_ye = min(ny, fin_y + fin_half_thickness)
        if fin_ys <= fin_ye && base_top_x <= fin_top_x
            mask[base_top_x:fin_top_x, fin_ys:fin_ye] .= true
        end
    end
    return mask
end

# ── parametry (wszyscy) ────────────────────────────────────────────────────────

@everywhere begin
    const Nx, Ny   = 1000, 1000
    const Lx, Ly   = 1000, 1000
    const dx       = Lx / (Nx - 1)
    const dy       = Ly / (Ny - 1)
    const dt       = 0.1
    const alpha    = 0.24
    const diffusion_coeff = alpha * dt / dx^2
    const n_steps  = 500
    const cool_temp = 20.0
    const heat_source = 2000.0
end

# ── logika workera (wszyscy) ───────────────────────────────────────────────────

@everywhere begin

    # Stan lokalny każdego workera (wypełniany przez init_worker!)
    mutable struct WorkerState
        local_field   ::Matrix{Float64}   # lokalny blok BEZ ghost cells
        ghost_buf     ::Matrix{Float64}   # blok + 1-cell border (z ghost cells)
        source_mask   ::BitMatrix         # maska źródła ciepła (lokalny blok)
        # rozmiary bloku
        nx::Int; ny::Int
        # sąsiedzi: worker-id lub 0 jeśli brak
        nb_xm::Int; nb_xp::Int           # sąsiad w −x / +x
        nb_ym::Int; nb_yp::Int           # sąsiad w −y / +y
        # kanały ghost cells: Dict[kierunek => RemoteChannel]
        # "xm", "xp", "ym", "yp"
        channels::Dict{String, Any}
    end

    const _wstate = Ref{WorkerState}()

    function heat_step_local!()
        ws  = _wstate[]
        buf = ws.ghost_buf
        fld = ws.local_field  
        nx, ny = ws.nx, ws.ny
        @inbounds for j in 2:ny+1
            @simd for i in 2:nx+1
                fld[i-1, j-1] = buf[i,j] + diffusion_coeff*(
                    buf[i+1,j] + buf[i-1,j] + buf[i,j+1] + buf[i,j-1] - 4*buf[i,j])
            end
        end
        # nałóż źródło ciepła
        fld[ws.source_mask] .= heat_source
    end

    # Wyślij ghost cells do sąsiadów (1 wiersz/kolumna z local_field)
    function send_ghosts!()
        ws  = _wstate[]
        fld = ws.local_field
        nx, ny = ws.nx, ws.ny

        ws.nb_xm != 0 && put!(ws.channels["send_xm"], copy(fld[1,   :]))
        ws.nb_xp != 0 && put!(ws.channels["send_xp"], copy(fld[nx,  :]))
        ws.nb_ym != 0 && put!(ws.channels["send_ym"], copy(fld[:,   1]))
        ws.nb_yp != 0 && put!(ws.channels["send_yp"], copy(fld[:, ny]))
    end

    # Odbierz ghost cells od sąsiadów i wstaw do ghost_buf
    function recv_ghosts!()
        ws  = _wstate[]
        buf = ws.ghost_buf
        nx, ny = ws.nx, ws.ny

        if ws.nb_xm != 0
            row = take!(ws.channels["recv_xm"])
            buf[1, 2:ny+1] .= row
        end
        if ws.nb_xp != 0
            row = take!(ws.channels["recv_xp"])
            buf[nx+2, 2:ny+1] .= row
        end
        if ws.nb_ym != 0
            col = take!(ws.channels["recv_ym"])
            buf[2:nx+1, 1] .= col
        end
        if ws.nb_yp != 0
            col = take!(ws.channels["recv_yp"])
            buf[2:nx+1, ny+2] .= col
        end

        # Skopiuj local_field do środka ghost_buf
        buf[2:nx+1, 2:ny+1] .= ws.local_field
    end

    function run_steps!(n)
        for _ in 1:n
            send_ghosts!()
            recv_ghosts!()
            heat_step_local!()
        end
    end

    function get_local_field()
        copy(_wstate[].local_field)
    end

    function init_worker!(init_slice, source_mask_local,
                          nx, ny,
                          nb_xm, nb_xp, nb_ym, nb_yp,
                          channels)
        ghost_buf = fill(cool_temp, nx+2, ny+2)
        ghost_buf[2:nx+1, 2:ny+1] .= init_slice

        _wstate[] = WorkerState(
            copy(init_slice), ghost_buf, source_mask_local,
            nx, ny,
            nb_xm, nb_xp, nb_ym, nb_yp,
            channels
        )
    end
end

# ── setup na kontrolerze ───────────────────────────────────────────────────────

const worker_ids = isempty(workers()) ? [myid()] : workers()
const n_workers  = length(worker_ids)
const Px, Py     = find_best_grid(n_workers)

println("Grid: $(Px)x$(Py), workers: $n_workers")

const block_nx = ceil(Int, Nx / Px)
const block_ny = ceil(Int, Ny / Py)

# Indeksy bloków (bez ghost cells)
const block_specs = map(1:n_workers) do p
    idx_x = (p-1) % Px + 1
    idx_y = div(p-1, Px) + 1
    x_s = (idx_x-1)*block_nx + 1;  x_e = min(idx_x*block_nx, Nx)
    y_s = (idx_y-1)*block_ny + 1;  y_e = min(idx_y*block_ny, Ny)
    (worker=worker_ids[p], idx_x=idx_x, idx_y=idx_y,
     x_s=x_s, x_e=x_e, y_s=y_s, y_e=y_e)
end

# Pomocnicza: który worker ma blok (ix, iy)?
function worker_at(ix, iy)
    (ix < 1 || ix > Px || iy < 1 || iy > Py) && return 0
    p = (iy-1)*Px + ix
    worker_ids[p]
end

# ── Tworzenie kanałów RemoteChannel (P2P ghost cells) ─────────────────────────
#
# Każda para sąsiadów (A, B) potrzebuje DWÓCH kanałów — jeden w każdą stronę:
#   ch_AtoB: A wkłada send_xp,  B odbiera recv_xm
#   ch_BtoA: B wkłada send_xm,  A odbiera recv_xp
# Kanał jest tworzony na workerze-nadawcy.

channel_map = Dict{Int, Dict{String,Any}}()
for blk in block_specs
    channel_map[blk.worker] = Dict{String,Any}()
end

for blk in block_specs
    w   = blk.worker
    ix  = blk.idx_x
    iy  = blk.idx_y

    # Para w ↔ w_xp (kierunek x)
    if ix < Px
        w_xp = worker_at(ix+1, iy)
        # w → w_xp
        ch1 = RemoteChannel(() -> Channel{Vector{Float64}}(2), w)
        channel_map[w]["send_xp"]     = ch1
        channel_map[w_xp]["recv_xm"]  = ch1
        # w_xp → w
        ch2 = RemoteChannel(() -> Channel{Vector{Float64}}(2), w_xp)
        channel_map[w_xp]["send_xm"]  = ch2
        channel_map[w]["recv_xp"]     = ch2
    end

    # Para w ↔ w_yp (kierunek y)
    if iy < Py
        w_yp = worker_at(ix, iy+1)
        # w → w_yp
        ch1 = RemoteChannel(() -> Channel{Vector{Float64}}(2), w)
        channel_map[w]["send_yp"]     = ch1
        channel_map[w_yp]["recv_ym"]  = ch1
        # w_yp → w
        ch2 = RemoteChannel(() -> Channel{Vector{Float64}}(2), w_yp)
        channel_map[w_yp]["send_ym"]  = ch2
        channel_map[w]["recv_yp"]     = ch2
    end
end

# Wypełnij brakujące kierunki (brzeg siatki) — puste Dict wpisy zostawiamy,
# ale init_worker! sprawdza nb_* == 0 przed użyciem kanału.

# ── Inicjalizacja pola i wysłanie danych do workerów ──────────────────────────

global sim_field = cool_temp * ones(Nx, Ny)
radiator_mask    = build_radiator_mask(Nx, Ny)
sim_field[radiator_mask] .= heat_source

println("Wysyłanie danych do workerów...")

init_futures = []
for blk in block_specs
    w    = blk.worker
    ix   = blk.idx_x
    iy   = blk.idx_y
    nx_b = blk.x_e - blk.x_s + 1
    ny_b = blk.y_e - blk.y_s + 1

    init_slice       = sim_field[blk.x_s:blk.x_e, blk.y_s:blk.y_e]
    source_mask_local = radiator_mask[blk.x_s:blk.x_e, blk.y_s:blk.y_e]

    nb_xm = worker_at(ix-1, iy)
    nb_xp = worker_at(ix+1, iy)
    nb_ym = worker_at(ix, iy-1)
    nb_yp = worker_at(ix, iy+1)

    cmap = channel_map[w]

    f = @spawnat w init_worker!(
        init_slice, source_mask_local,
        nx_b, ny_b,
        nb_xm, nb_xp, nb_ym, nb_yp,
        cmap
    )
    push!(init_futures, f)
end
fetch.(init_futures)
println("Inicjalizacja zakończona!")

# ── Główna pętla — kontroler tylko startuje i zbiera wyniki ───────────────────

println("Start symulacji P2P ($n_steps kroków)...")
@time begin
    run_futures = [@spawnat blk.worker run_steps!(n_steps) for blk in block_specs]
    fetch.(run_futures)
end
println("Symulacja zakończona!")

# ── Zbieranie wyniku (tylko raz, po wszystkich krokach) ───────────────────────

result_field = zeros(Nx, Ny)
for blk in block_specs
    result_field[blk.x_s:blk.x_e, blk.y_s:blk.y_e] =
        fetch(@spawnat blk.worker get_local_field())
end

println("Wynik zebrany. Maks temperatura: $(maximum(result_field))")
