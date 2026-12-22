#include "py/mphal.h"
#include "py/runtime.h"
#include "py/lexer.h"
#include "py/compile.h"
#include "py/objfun.h"
#include "py/obj.h"
#include "py/nlr.h"
#include "stm32u5xx_hal.h"
#include "stm32u5xx_ll_icache.h"

void STMCAL_U575_board_early_init(void) {
    // Enable ICACHE for performance (flash at 160MHz).
    if (!LL_ICACHE_IsEnabled()) {
        LL_ICACHE_Enable();
    }
    while (!LL_ICACHE_IsEnabled()) {}

    mp_hal_pin_config(pyb_pin_PWR_HOLD, MP_HAL_PIN_MODE_OUTPUT, MP_HAL_PIN_PULL_NONE, 0);
    mp_hal_pin_config_speed(pyb_pin_PWR_HOLD, MP_HAL_PIN_SPEED_HIGH);
    mp_hal_pin_write(pyb_pin_PWR_HOLD, 1);

    mp_hal_pin_config(pyb_pin_BAT_ADC_SWITCH, MP_HAL_PIN_MODE_ANALOG, MP_HAL_PIN_PULL_NONE, 0);

    mp_hal_pin_config(pyb_pin_BLE_POWER, MP_HAL_PIN_MODE_ANALOG, MP_HAL_PIN_PULL_NONE, 0);
}

int STMCAL_U575_board_run_main_py(void *state) {
    extern int boardctrl_run_main_py(void *state);
    return boardctrl_run_main_py(state);
}

void STMCAL_U575_board_startup_code(void) {
  static const char startup_code[] =
    "import stmcal, time, math\n"
    "W=192\n"
    "H=64\n"
    "N=15\n"
    "HALF=N//2\n"
    "STEP=5\n"
    "GRID=[]\n"
    "for rz in range(N):\n"
    " for cx in range(N):\n"
    "  GRID.append(((cx-HALF)*STEP,(rz-HALF)*STEP))\n"
    "PTS=[0]*(N*N*2)\n"
    "LVL=[0]*(N*N)\n"
    "info=stmcal.sysinfo()\n"
    "clk=info.get('sysclk',0)//1000000\n"
    "ic='I1' if info.get('icache') else 'I0'\n"
    "delay=stmcal.lcd_delay()\n"

    "def seg(a,b):\n"
    " ia=a*2\n"
    " ib=b*2\n"
    " stmcal.line(PTS[ia],PTS[ia+1],PTS[ib],PTS[ib+1])\n"
    "\n"
    "def pj(x,y,z,ca,sa):\n"
    " xx=x*ca-z*sa\n"
    " zz=x*sa+z*ca\n"
    " yy=y*0.82-zz*0.57\n"
    " dz=y*0.57+zz*0.82+92\n"
    " return int(96+xx*126/dz),int(31-yy*88/dz)\n"

    "def draw(frame,fps,draw_us,flush_us,total_us):\n"
    " stmcal.fill(0)\n"
    " t=frame*0.055\n"
    " ca=math.cos(t)\n"
    " sa=math.sin(t)\n"
    " cb=0.82\n"
    " sb=0.57\n"
    " for p in range(N*N):\n"
    "  x,z=GRID[p]\n"
    "  y=math.sin(x*0.16+t*1.3)*10+math.cos(z*0.18-t)*8+math.sin((x+z)*0.09+t)*5\n"
    "  xx=x*ca-z*sa\n"
    "  zz=x*sa+z*ca\n"
    "  yy=y*cb-zz*sb\n"
    "  dz=y*sb+zz*cb+92\n"
    "  q=p*2\n"
    "  PTS[q]=int(96+xx*126/dz)\n"
    "  PTS[q+1]=int(31-yy*88/dz)\n"
    "  LVL[p]=max(0,min(3,int((y+24)//10)))\n"
    " x0,y0=pj(-39,-25,-39,ca,sa)\n"
    " x1,y1=pj(39,-25,-39,ca,sa)\n"
    " x2,y2=pj(39,-25,39,ca,sa)\n"
    " x3,y3=pj(-39,-25,39,ca,sa)\n"
    " stmcal.line(x0,y0,x1,y1)\n"
    " stmcal.line(x1,y1,x2,y2)\n"
    " stmcal.line(x2,y2,x3,y3)\n"
    " stmcal.line(x3,y3,x0,y0)\n"
    " xo,yo=pj(0,-25,0,ca,sa)\n"
    " xa,ya=pj(43,-25,0,ca,sa)\n"
    " za,zb=pj(0,-25,43,ca,sa)\n"
    " yaa,yab=pj(0,28,0,ca,sa)\n"
    " stmcal.line(xo,yo,xa,ya)\n"
    " stmcal.line(xo,yo,za,zb)\n"
    " stmcal.line(xo,yo,yaa,yab)\n"
    " for r in range(N):\n"
    "  base=r*N\n"
    "  for c in range(N-1):\n"
    "   seg(base+c,base+c+1)\n"
    " for c in range(N):\n"
    "  for r in range(N-1):\n"
    "   seg(r*N+c,(r+1)*N+c)\n"
    " for p in range(N*N):\n"
    "  lv=LVL[p]\n"
    "  if lv:\n"
    "   q=p*2\n"
    "   sx=PTS[q]\n"
    "   sy=PTS[q+1]\n"
    "   for k in range(lv):\n"
    "    o=k*2-lv\n"
    "    stmcal.line(sx+o,sy-2,sx+o+1,sy+2+lv)\n"
    " stmcal.line(0,54,191,54)\n"
    " stmcal.text(str(fps)+' D'+str(draw_us)+' F'+str(flush_us)+' T'+str(total_us),0,56)\n"

    "frames=0\n"
    "total=0\n"
    "fps=0\n"
    "draw_us=0\n"
    "flush_us=0\n"
    "total_us=0\n"
    "last=time.ticks_ms()\n"
    "while True:\n"
    " if stmcal.pressed(4,3):\n"
    "  if not stmcal.pressed(5,5):\n"
    "   break\n"
    " t0=time.ticks_us()\n"
    " draw(total,fps,draw_us,flush_us,total_us)\n"
    " t1=time.ticks_us()\n"
    " stmcal.flush()\n"
    " t2=time.ticks_us()\n"
    " draw_us=time.ticks_diff(t1,t0)\n"
    " flush_us=time.ticks_diff(t2,t1)\n"
    " total_us=time.ticks_diff(t2,t0)\n"
    " frames+=1\n"
    " total+=1\n"
    " now=time.ticks_ms()\n"
    " dt=time.ticks_diff(now,last)\n"
    " if dt>=1000:\n"
    "  fps=(frames*1000)//dt\n"
    "  frames=0\n"
    "  last=now\n";
    
    mp_lexer_t *lex = mp_lexer_new_from_str_len(
        MP_QSTR__lt_string_gt_,
        startup_code,
        sizeof(startup_code) - 1,
        0);
    if (lex != NULL) {
        nlr_buf_t nlr;
        if (nlr_push(&nlr) == 0) {
            mp_obj_t module_fun = mp_parse_compile_execute(lex, MP_PARSE_FILE_INPUT, mp_globals_get(), mp_locals_get());
            (void)module_fun;
            nlr_pop();
        } else if (!mp_obj_is_subclass_fast(MP_OBJ_FROM_PTR(((mp_obj_base_t *)nlr.ret_val)->type), MP_OBJ_FROM_PTR(&mp_type_KeyboardInterrupt))) {
            nlr_raise(MP_OBJ_FROM_PTR(nlr.ret_val));
        }
    }
}
